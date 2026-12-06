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
	_ = conn.SetReadDeadline(time.Now().Add(15 * time.Second))
	reader := bufio.NewReaderSize(conn, 64*1024)
	firstLine, err := readInteractiveLine(reader, interactiveMaxStartMessage)
	if err != nil || len(firstLine) > interactiveMaxStartMessage {
		return
	}
	var start interactiveMessage
	if err := json.Unmarshal(firstLine, &start); err != nil || start.Type != "start" {
		return
	}
	_ = conn.SetReadDeadline(time.Time{})
	writer := &interactiveWriter{enc: json.NewEncoder(conn), conn: conn}

	if err := validateRunRequest(start.Code, nil); err != nil {
		_ = writer.send(map[string]any{"type": "error", "message": err.Error()})
		return
	}
	if err := verifyPolicyAttestation(kind, "standard", start.Code, start.Attestation); err != nil {
		log.Printf("%s-runner rejected interactive unattested source: %v", kind, err)
		_ = writer.send(map[string]any{"type": "error", "message": "Код не прошёл обязательную проверку безопасности."})
		return
	}

	select {
	case runnerJobSlots <- struct{}{}:
		defer func() { <-runnerJobSlots }()
	case <-time.After(10 * time.Second):
		_ = writer.send(map[string]any{"type": "error", "message": "Раннер занят. Повторите запуск через несколько секунд."})
		return
	}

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
		_ = writer.send(map[string]any{"type": "exit", "exitCode": compileErr.ExitCode, "reason": firstNonEmpty(compileErr.Status, "compile_error"), "durationMs": 0})
		return
	}

	childEnv, err := interactiveEnvironment(kind, program, runtimeMs)
	if err != nil {
		log.Printf("%s-runner interactive sandbox unavailable: %v", kind, err)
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
	runtimeCtx, cancelRuntime := context.WithTimeout(context.Background(), time.Duration(runtimeMs)*time.Millisecond)
	defer cancelRuntime()
	cmd := exec.CommandContext(runtimeCtx, program.Cmd, program.Args...)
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
	_ = writer.send(map[string]any{"type": "status", "phase": "running", "message": "Программа запущена", "pid": cmd.Process.Pid})

	// Stop is idempotent and uses the os.Process handle (not a potentially
	// recycled numeric process-group ID). Standard sandboxes prohibit child
	// processes; threads terminate with the process. Wait below reaps it.
	var stopOnce sync.Once
	var reasonMutex sync.Mutex
	stopReason := ""
	stopProcess := func(reason string) {
		stopOnce.Do(func() {
			reasonMutex.Lock()
			stopReason = reason
			reasonMutex.Unlock()
			_ = cmd.Process.Kill()
		})
	}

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
					_ = writer.send(map[string]any{"type": "output", "stream": "system", "data": "\r\n[TaskForge] Вывод остановлен: превышено ограничение 2 МБ.\r\n"})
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
	timedOut := runtimeCtx.Err() == context.DeadlineExceeded
	cancelRuntime()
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

	exitCode := 0
	reason := "completed"
	if waitErr != nil {
		reason = "runtime_error"
		if exitError, ok := waitErr.(*exec.ExitError); ok {
			exitCode = exitError.ExitCode()
			if state, ok := exitError.Sys().(syscall.WaitStatus); ok && state.Signaled() {
				exitCode = 128 + int(state.Signal())
			}
		} else {
			exitCode = 1
		}
	}
	reasonMutex.Lock()
	requestedStop := stopReason
	reasonMutex.Unlock()
	if timedOut {
		reason, exitCode = "time_limit", 124
	} else if requestedStop == "output_limit" {
		reason, exitCode = "output_limit", 125
	} else if requestedStop != "" && waitErr != nil {
		reason = requestedStop
	}

	_ = writer.send(map[string]any{
		"type":       "exit",
		"exitCode":   exitCode,
		"reason":     reason,
		"durationMs": time.Since(startedAt).Milliseconds(),
	})
}

func interactiveEnvironment(kind string, program *preparedProgram, runtimeMs int) ([]string, error) {
	baseEnv := append(runnerChildEnvironment(), "TERM=xterm-256color", "COLORTERM=truecolor")
	var sandbox []string
	if kind == "cpp" {
		sandbox = append(sandbox, "TASKFORGE_LIMIT_CPU_SECONDS="+strconv.Itoa((runtimeMs+999)/1000+2))
	} else {
		extra, err := sandboxRuntimeEnvironment(runtimeMs)
		if err != nil {
			return nil, err
		}
		sandbox = append(sandbox, extra...)
	}
	return append(append(baseEnv, sandbox...), program.Env...), nil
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
