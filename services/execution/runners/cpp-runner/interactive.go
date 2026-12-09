package main

import (
	"bufio"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
	"unicode/utf8"
)

const (
	interactiveCompileTimeout  = 30 * time.Second
	interactiveMaxRuntime      = 120 * time.Second
	interactiveCPULimitSeconds = 5
	interactiveMaxOutputBytes  = 2 * 1024 * 1024
	interactiveMaxInputBytes   = 1024 * 1024
	interactiveMaxMessage      = 128 * 1024
	interactiveMaxStartMessage = 1536 * 1024
)

var runnerJobSlots = make(chan struct{}, 1)

type interactiveMessage struct {
	Type          string             `json:"type"`
	Code          string             `json:"code,omitempty"`
	Data          string             `json:"data,omitempty"`
	Columns       int                `json:"columns,omitempty"`
	Rows          int                `json:"rows,omitempty"`
	TimeLimitMs   int                `json:"timeLimitMs,omitempty"`
	MemoryLimitMb int                `json:"memoryLimitMb,omitempty"`
	Attestation   *policyAttestation `json:"attestation,omitempty"`
}

type interactiveWriter struct {
	mutex sync.Mutex
	enc   *json.Encoder
	conn  net.Conn
}

func (w *interactiveWriter) send(value any) error {
	w.mutex.Lock()
	defer w.mutex.Unlock()
	_ = w.conn.SetWriteDeadline(time.Now().Add(5 * time.Second))
	return w.enc.Encode(value)
}

func startInteractiveServer(kind string) {
	port := env("INTERACTIVE_PORT", "9090")
	listener, err := net.Listen("tcp", ":"+port)
	if err != nil {
		log.Fatalf("%s-runner interactive listener failed: %v", kind, err)
	}
	log.Printf("%s-runner interactive console listening on :%s", kind, port)
	go func() {
		for {
			conn, acceptErr := listener.Accept()
			if acceptErr != nil {
				log.Printf("%s-runner interactive accept failed: %v", kind, acceptErr)
				time.Sleep(250 * time.Millisecond)
				continue
			}
			go handleInteractiveConnection(kind, conn)
		}
	}()
}

func handleInteractiveConnection(kind string, conn net.Conn) {
	defer conn.Close()
	reader, start, reserved := reserveInteractiveStart(kind, conn, runnerJobSlots, 15*time.Second)
	if !reserved {
		return
	}
	defer func() { <-runnerJobSlots }()
	writer := &interactiveWriter{enc: json.NewEncoder(conn), conn: conn}

	columns := clampInteractive(start.Columns, 40, 240, 110)
	rows := clampInteractive(start.Rows, 10, 80, 30)
	runtimeMs := clampInteractive(start.TimeLimitMs, 1_000, int(interactiveMaxRuntime/time.Millisecond), int(interactiveMaxRuntime/time.Millisecond))
	memoryMb := clampInteractive(start.MemoryLimitMb, minMemoryLimitMb, maxMemoryLimitMb, defaultMemoryMb(kind))

	_ = writer.send(map[string]any{"type": "status", "phase": "compiling", "message": "Компиляция..."})
	dir, err := os.MkdirTemp("", "taskforge-"+kind+"-interactive-")
	if err != nil {
		_ = writer.send(map[string]any{"type": "error", "message": "Не удалось создать временную среду запуска."})
		return
	}
	defer os.RemoveAll(dir)

	compileCtx, cancelCompile := context.WithTimeout(context.Background(), interactiveCompileTimeout)
	program, compileErr := compileProgramContext(compileCtx, kind, start.Code, dir, int(interactiveCompileTimeout/time.Millisecond), memoryMb)
	cancelCompile()
	if compileErr != nil {
		compileErr = sanitizeProcessResult(compileErr)
		text := ""
		if compileErr.CompileStderr != nil {
			text = *compileErr.CompileStderr
		}
		if strings.TrimSpace(text) == "" {
			text = compileErr.Stderr
		}
		if strings.TrimSpace(text) == "" {
			text = "Компиляция завершилась с ошибкой.\r\n"
		}
		_ = writer.send(map[string]any{"type": "output", "stream": "stderr", "data": normalizeTerminalText(text)})
		reason := firstNonEmpty(compileErr.Status, "compile_error")
		if reason == "time_limit" || reason == "compile_time_limit" {
			reason = "compile_time_limit"
		} else if reason == "runtime_error" {
			reason = "judge_unavailable"
		}
		_ = writer.send(map[string]any{"type": "exit", "exitCode": compileErr.ExitCode, "reason": reason, "durationMs": 0, "compileLimitMs": interactiveCompileTimeout.Milliseconds()})
		return
	}

	childEnv, err := interactiveEnvironment(kind, program, runtimeMs)
	if err != nil {
		log.Printf("%s-runner interactive sandbox unavailable: %T", kind, err)
		_ = writer.send(map[string]any{"type": "error", "message": "Защищённая среда запуска временно недоступна."})
		return
	}

	// The submitted program, not a util-linux script wrapper, is the direct
	// child. The runner always waits for it, including on stop/disconnect.
	master, slave, err := openInteractivePTY(columns, rows)
	if err != nil {
		_ = writer.send(map[string]any{"type": "error", "message": "Не удалось открыть защищённый терминал."})
		return
	}
	defer master.Close()
	defer slave.Close()
	cmd := exec.Command(program.Cmd, program.Args...)
	cmd.Dir = program.Cwd
	cmd.Env = childEnv
	cmd.Stdin, cmd.Stdout, cmd.Stderr = slave, slave, slave
	cmd.SysProcAttr = interactiveProcessAttributes()

	startedAt := time.Now()
	if err := cmd.Start(); err != nil {
		_ = writer.send(map[string]any{"type": "error", "message": "Не удалось запустить программу."})
		return
	}
	// Close the parent's copy so EOF/EIO arrives when the submitted process exits.
	_ = slave.Close()

	// Record the cause at the point where the runner requests termination.
	// A late timer or input error must not relabel an already reaped process.
	var reasonMutex sync.Mutex
	stopReason := ""
	processFinished := false
	stopProcess := func(reason string) {
		reasonMutex.Lock()
		defer reasonMutex.Unlock()
		if processFinished || stopReason != "" {
			return
		}
		if err := cmd.Process.Kill(); err == nil {
			stopReason = reason
		}
	}
	wallTimer := time.AfterFunc(time.Duration(runtimeMs)*time.Millisecond, func() { stopProcess("time_limit") })
	defer wallTimer.Stop()
	_ = writer.send(map[string]any{"type": "status", "phase": "running", "message": "Программа запущена", "pid": cmd.Process.Pid})

	outputDone := make(chan struct{})
	go func() {
		defer close(outputDone)
		var totalOutput int64
		buffer := make([]byte, 4096)
		pendingUTF8 := make([]byte, 0, utf8.UTFMax)
		for {
			n, readErr := master.Read(buffer)
			if n > 0 {
				left := interactiveMaxOutputBytes - totalOutput
				take := n
				if int64(take) > left {
					take = int(left)
				}
				totalOutput += int64(take)
				complete, pending := splitUTF8Prefix(append(pendingUTF8, buffer[:take]...))
				pendingUTF8 = append(pendingUTF8[:0], pending...)
				if len(complete) > 0 {
					if err := writer.send(map[string]any{"type": "output", "stream": "stdout", "data": string(complete)}); err != nil {
						stopProcess("disconnected")
						return
					}
				}
				if take < n || totalOutput >= interactiveMaxOutputBytes {
					stopProcess("output_limit")
					return
				}
			}
			if readErr != nil {
				if len(pendingUTF8) > 0 {
					_ = writer.send(map[string]any{"type": "output", "stream": "stdout", "data": strings.ToValidUTF8(string(pendingUTF8), "�")})
				}
				return
			}
		}
	}()

	go func() {
		totalInput := 0
		for {
			line, readErr := readInteractiveLine(reader, interactiveMaxMessage)
			if readErr != nil {
				stopProcess("disconnected")
				return
			}
			var message interactiveMessage
			if json.Unmarshal(line, &message) != nil {
				continue
			}
			switch message.Type {
			case "input":
				totalInput += len(message.Data)
				if totalInput > interactiveMaxInputBytes {
					stopProcess("input_limit")
					return
				}
				_ = master.SetWriteDeadline(time.Now().Add(time.Second))
				if _, err := io.WriteString(master, message.Data); err != nil {
					stopProcess("input_error")
					return
				}
			case "interrupt":
				_ = master.SetWriteDeadline(time.Now().Add(time.Second))
				_, _ = io.WriteString(master, "\x03")
			case "stop":
				stopProcess("stopped")
				return
			case "resize":
				_ = resizeInteractivePTY(master, clampInteractive(message.Columns, 40, 240, 110), clampInteractive(message.Rows, 10, 80, 30))
			}
		}
	}()

	waitErr := cmd.Wait()
	durationMs := time.Since(startedAt).Milliseconds()
	wallTimer.Stop()
	reasonMutex.Lock()
	processFinished = true
	requestedStop := stopReason
	reasonMutex.Unlock()
	// Do not signal a numeric PID after Wait. Allow final PTY
	// output to drain, but do not let a stuck client hold the job slot forever.
	_ = master.SetReadDeadline(time.Now().Add(2 * time.Second))
	select {
	case <-outputDone:
	case <-time.After(7 * time.Second):
		_ = master.Close()
		_ = conn.SetWriteDeadline(time.Now())
		<-outputDone
	}
	_ = master.Close()

	exitCode, reason, signal, cpuTimeMs := interactiveExitResult(waitErr, cmd.ProcessState, requestedStop)
	_ = writer.send(map[string]any{
		"type":        "exit",
		"exitCode":    exitCode,
		"reason":      reason,
		"durationMs":  durationMs,
		"cpuTimeMs":   cpuTimeMs,
		"signal":      signal,
		"cpuLimitMs":  interactiveCPULimitSeconds * 1000,
		"timeLimitMs": runtimeMs,
	})
}

// Linux sends SIGKILL directly when the soft and hard CPU limits are equal.
// A bare exit code 137 is not evidence of a CPU limit: use wait status and
// kernel-accounted CPU consumption, never the submitted program's output.
func interactiveExitResult(waitErr error, state *os.ProcessState, requestedStop string) (int, string, int, int64) {
	exitCode, signal, cpuTimeMs := 0, 0, int64(0)
	if state != nil {
		cpuTimeMs = (state.UserTime() + state.SystemTime()).Milliseconds()
		exitCode = state.ExitCode()
		if status, ok := state.Sys().(syscall.WaitStatus); ok && status.Signaled() {
			signal = int(status.Signal())
			exitCode = 128 + signal
		}
	} else if waitErr != nil {
		exitCode = 1
	}
	reason := interactiveExitReason(exitCode, signal, cpuTimeMs, requestedStop)
	if waitErr != nil && state == nil && requestedStop == "" {
		reason = "judge_unavailable"
	}
	return exitCode, reason, signal, cpuTimeMs
}

func interactiveExitReason(exitCode, signal int, cpuTimeMs int64, requestedStop string) string {
	// The runner's explicit stop takes precedence only if the child actually
	// died from its SIGKILL (a normal exit or another signal may win the race).
	if requestedStop != "" && signal == int(syscall.SIGKILL) {
		return requestedStop
	}
	switch syscall.Signal(signal) {
	case syscall.SIGXCPU:
		return "cpu_limit"
	case syscall.SIGKILL:
		// wait4 CPU accounting can differ slightly from the kernel limit clock.
		// This tolerance affects classification only, never the enforced limit.
		if cpuTimeMs >= interactiveCPULimitSeconds*1000-100 {
			return "cpu_limit"
		}
		return "killed"
	case syscall.SIGINT:
		return "interrupted"
	case syscall.SIGSEGV:
		return "segmentation_fault"
	case syscall.SIGFPE:
		return "arithmetic_fault"
	case syscall.SIGILL:
		return "illegal_instruction"
	case syscall.SIGABRT:
		return "aborted"
	case syscall.SIGSYS:
		return "bad_system_call"
	case syscall.SIGXFSZ:
		return "file_size_limit"
	case 0:
		if exitCode == 0 {
			return "completed"
		}
		return "runtime_error"
	default:
		return "signal"
	}
}

func interactiveEnvironment(kind string, program *preparedProgram, runtimeMs int) ([]string, error) {
	baseEnv := append(runnerChildEnvironment(), "TERM=xterm-256color", "COLORTERM=truecolor")
	var sandbox []string
	if kind != "cpp" {
		extra, err := sandboxRuntimeEnvironment(runtimeMs)
		if err != nil {
			return nil, err
		}
		sandbox = append(sandbox, extra...)
	}
	env := append(append(baseEnv, sandbox...), program.Env...)
	// os/exec keeps the last value for duplicate environment keys. Override
	// only the interactive CPU budget; the wall-clock timeout is independent.
	return append(env, "TASKFORGE_LIMIT_CPU_SECONDS="+strconv.Itoa(interactiveCPULimitSeconds)), nil
}

// ReadSlice bounds allocations even if the peer never sends a newline.
func readInteractiveLine(reader *bufio.Reader, limit int) ([]byte, error) {
	var line []byte
	for {
		part, err := reader.ReadSlice('\n')
		if len(part) > limit-len(line) {
			return nil, fmt.Errorf("interactive message exceeds limit")
		}
		line = append(line, part...)
		if err == bufio.ErrBufferFull {
			continue
		}
		return line, err
	}
}

func splitUTF8Prefix(data []byte) ([]byte, []byte) {
	index := 0
	for index < len(data) {
		if data[index] < utf8.RuneSelf {
			index++
			continue
		}
		if !utf8.FullRune(data[index:]) {
			return data[:index], data[index:]
		}
		_, size := utf8.DecodeRune(data[index:])
		if size <= 0 {
			size = 1
		}
		index += size
	}
	return data, nil
}

func normalizeTerminalText(value string) string {
	value = sanitizeRunnerText(value)
	value = strings.ReplaceAll(value, "\r\n", "\n")
	return strings.ReplaceAll(value, "\n", "\r\n")
}

func clampInteractive(value, minimum, maximum, fallback int) int {
	if value <= 0 {
		value = fallback
	}
	if value < minimum {
		return minimum
	}
	if value > maximum {
		return maximum
	}
	return value
}

func firstNonEmpty(values ...string) string {
	for _, value := range values {
		if strings.TrimSpace(value) != "" {
			return value
		}
	}
	return ""
}

func interactiveWorkFile(dir, name string) string {
	return filepath.Join(dir, name)
}

func sandboxRuntimeEnvironment(timeMs int) ([]string, error) {
	return []string{"TASKFORGE_LIMIT_CPU_SECONDS=" + strconv.Itoa((timeMs+999)/1000+2)}, nil
}
