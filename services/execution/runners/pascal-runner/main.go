package main

import (
	"bytes"
	"context"
	"debug/elf"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strconv"
	"strings"
	"syscall"
	"time"
)

const (
	maxOutLen                 = 1_000_000
	maxTestResultPreviewBytes = 8 * 1024
	maxRequestBytes           = 16 << 20
	maxCodeBytes              = 1 << 20
	maxInputBytes             = 1 << 20
	maxExpectedOutputBytes    = 1 << 20
	maxTestsPerRequest        = 128
	maxTotalTestDataBytes     = 12 << 20
	minTimeLimitMs            = 100
	maxTimeLimitMs            = 30_000
	minMemoryLimitMb          = 32
	maxMemoryLimitMb          = 512
	maxBatchDuration          = 40 * time.Second
	prSetDumpable             = 4
)

type runRequest struct {
	Code          string             `json:"code"`
	Runtime       *string            `json:"runtime,omitempty"`
	Input         *string            `json:"input"`
	TimeLimitMs   *int               `json:"timeLimitMs"`
	MemoryLimitMb *int               `json:"memoryLimitMb"`
	Attestation   *policyAttestation `json:"attestation"`
}

type testCase struct {
	Input          *string `json:"input"`
	ExpectedOutput *string `json:"expectedOutput"`
	IsHidden       bool    `json:"isHidden"`
}

type testsRequest struct {
	Code          string             `json:"code"`
	Runtime       *string            `json:"runtime,omitempty"`
	Tests         []testCase         `json:"tests"`
	TimeLimitMs   *int               `json:"timeLimitMs"`
	MemoryLimitMb *int               `json:"memoryLimitMb"`
	Attestation   *policyAttestation `json:"attestation"`
}

type processResult struct {
	Status        string  `json:"status,omitempty"`
	ExitCode      int     `json:"exitCode"`
	Stdout        string  `json:"stdout"`
	Stderr        string  `json:"stderr"`
	CompileStderr *string `json:"compileStderr"`
}

type testResult struct {
	Input          string  `json:"input"`
	ExpectedOutput string  `json:"expectedOutput"`
	ActualOutput   string  `json:"actualOutput"`
	Passed         bool    `json:"passed"`
	Status         string  `json:"status,omitempty"`
	ExitCode       int     `json:"exitCode,omitempty"`
	Stderr         string  `json:"stderr"`
	CompileStderr  *string `json:"compileStderr,omitempty"`
	Hidden         bool    `json:"hidden"`
}

func scrubHiddenResult(r testResult) testResult {
	// Runners are internal services. They must keep the full result so the
	// solutions-api can decide what to reveal based on the requester role.
	// Ordinary users never talk to runners directly and are scrubbed there.
	return r
}

type limitedBuffer struct {
	buf      bytes.Buffer
	max      int
	onLimit  func()
	exceeded bool
}

func (b *limitedBuffer) Write(p []byte) (int, error) {
	if b.max <= 0 {
		return len(p), nil
	}
	left := b.max - b.buf.Len()
	if left > 0 {
		if len(p) > left {
			_, _ = b.buf.Write(p[:left])
		} else {
			_, _ = b.buf.Write(p)
		}
	}
	if len(p) > left && !b.exceeded {
		b.exceeded = true
		if b.onLimit != nil {
			b.onLimit()
		}
	}
	return len(p), nil
}

func (b *limitedBuffer) String() string {
	return strings.ReplaceAll(b.buf.String(), "\r\n", "\n")
}

// Judge against the complete bounded stdout above; return only a small preview
// in the result JSON to avoid multiplying megabytes across results/cases/raw.
func previewCaseText(s string) string {
	return previewCaseTextWithLimit(s, maxTestResultPreviewBytes)
}

// The worker accepts at most 2 MiB of runner JSON. At the maximum 128
// tests, four independently escaped fields per result would exceed that
// limit even though every individual field was correctly truncated.
// Leave 256 KiB for JSON metadata and truncation markers. Six is the
// maximum JSON expansion for one byte (e.g. a control character).
func testBatchPreviewLimit(testCount int) int {
	if testCount < 1 {
		testCount = 1
	}
	const envelopeBytes = 2 * 1024 * 1024
	const jsonOverheadBytes = 256 * 1024
	const fieldsPerCase = 4
	const worstCaseEscapeExpansion = 6
	limit := (envelopeBytes - jsonOverheadBytes) / (testCount * fieldsPerCase * worstCaseEscapeExpansion)
	if limit > maxTestResultPreviewBytes {
		return maxTestResultPreviewBytes
	}
	if limit < 1 {
		return 1
	}
	return limit
}

func previewCaseTextWithLimit(s string, maxBytes int) string {
	if len(s) <= maxBytes {
		return s
	}
	end := maxBytes
	for end > 0 && (s[end]&0xc0) == 0x80 {
		end--
	}
	return s[:end] + "...<preview truncated>"
}

func previewCompilerDiagnostic(s *string, maxBytes int) *string {
	if s == nil {
		return nil
	}
	preview := previewCaseTextWithLimit(*s, maxBytes)
	return &preview
}

type commandResult struct {
	ExitCode      int
	Stdout        string
	Stderr        string
	TimedOut      bool
	OutputLimited bool
	Signal        syscall.Signal
	CPUTimeMs     int64
}

type preparedProgram struct {
	Cwd  string
	Cmd  string
	Args []string
	Env  []string
}

func ptr[T any](v T) *T { return &v }

var tmpTaskforgePathPattern = regexp.MustCompile(`/tmp/taskforge-[^\s:]+`)
var tmpGoBuildPathPattern = regexp.MustCompile(`/tmp/go-build[^\s:]+`)
var appPathPattern = regexp.MustCompile(`/app/[^\s:]+`)

func sanitizeRunnerText(value string) string {
	if strings.TrimSpace(value) == "" {
		return value
	}
	s := tmpTaskforgePathPattern.ReplaceAllString(value, "[временный файл]")
	s = tmpGoBuildPathPattern.ReplaceAllString(s, "[временный файл]")
	s = appPathPattern.ReplaceAllString(s, "[внутренний файл]")
	return s
}

func friendlyRunnerError(value string) string {
	lower := strings.ToLower(value)
	if strings.Contains(lower, "fork/exec") && strings.Contains(lower, "permission denied") {
		return "Не удалось запустить программу: нет прав на выполнение файла проверки."
	}
	return sanitizeRunnerText(value)
}

func sanitizeProcessResult(result *processResult) *processResult {
	if result == nil {
		return nil
	}
	result.Stderr = friendlyRunnerError(result.Stderr)
	if result.CompileStderr != nil {
		cleaned := sanitizeRunnerText(*result.CompileStderr)
		result.CompileStderr = &cleaned
	}
	return result
}

func env(name, fallback string) string {
	v := strings.TrimSpace(os.Getenv(name))
	if v == "" {
		return fallback
	}
	return v
}

func boundedIntValue(v *int, fallback, minimum, maximum int) int {
	value := fallback
	if v != nil && *v > 0 {
		value = *v
	}
	if value < minimum {
		return minimum
	}
	if value > maximum {
		return maximum
	}
	return value
}

func strValue(v *string) string {
	if v == nil {
		return ""
	}
	return *v
}

func normalizeOutputForComparison(value string) string {
	value = strings.ReplaceAll(value, "\r\n", "\n")
	value = strings.ReplaceAll(value, "\r", "\n")
	lines := strings.Split(value, "\n")
	for i := range lines {
		// A trailing ASCII space at the end of an output line is intentionally
		// ignored. Leading spaces and whitespace inside the line stay significant.
		lines[i] = strings.TrimRight(lines[i], " ")
	}
	return strings.TrimRight(strings.Join(lines, "\n"), "\n")
}

func runnerChildEnvironment() []string {
	result := []string{
		"HOME=/tmp",
		"TMPDIR=/tmp",
		"TASKFORGE_SUBMISSION=1",
	}
	for _, key := range []string{"PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ", "JAVA_HOME", "NODE_PATH"} {
		if value := strings.TrimSpace(os.Getenv(key)); value != "" {
			result = append(result, key+"="+value)
		}
	}
	return result
}

func pascalSandboxAssets() error {
	guardInfo, err := os.Stat("/app/taskforge_pascal_sandbox_guard.o")
	if err != nil {
		return err
	}
	if !guardInfo.Mode().IsRegular() {
		return fmt.Errorf("sandbox guard is not a regular file")
	}
	entries, err := os.ReadDir("/opt/taskforge/pascal-guard")
	if err != nil {
		return err
	}
	for _, entry := range entries {
		if !entry.IsDir() && strings.EqualFold(entry.Name(), "taskforgesandboxguard.ppu") {
			return nil
		}
	}
	return fmt.Errorf("sandbox unit is missing")
}

func sandboxRuntimeEnvironment(kind string, timeMs int) ([]string, error) {
	if err := pascalSandboxAssets(); err != nil {
		return nil, err
	}
	cpuSeconds := (timeMs+999)/1000 + 2
	if cpuSeconds < 2 {
		cpuSeconds = 2
	}
	profile := "managed"
	if kind == "pascalabc" {
		profile = "image"
	}
	env := []string{
		"TASKFORGE_SUBMISSION=1",
		"TASKFORGE_SANDBOX_PROFILE=" + profile,
		"TASKFORGE_LIMIT_CPU_SECONDS=" + strconv.Itoa(cpuSeconds),
		"TASKFORGE_LIMIT_FSIZE_MB=16",
		"TASKFORGE_LIMIT_NOFILE=128",
	}
	if kind == "pascalabc" {
		preload, err := imageMode_sandboxPreloadPath()
		if err != nil {
			return nil, err
		}
		env = append(env,
			"LD_PRELOAD="+preload,
			"MONO_REGISTRY_PATH=/tmp/mono-registry",
			"DOTNET_EnableDiagnostics=0",
			"COMPlus_EnableDiagnostics=0",
		)
	}
	return env, nil
}

func normalizePascalRuntime(value *string) string {
	if value == nil {
		return "pascal"
	}
	switch strings.ToLower(strings.TrimSpace(*value)) {
	case "pascalabc", "pascalabcnet", "pascalabc.net", "pabc":
		return "pascalabc"
	default:
		return "pascal"
	}
}

func hardenRunnerProcess() error {
	_, _, errno := syscall.Syscall6(syscall.SYS_PRCTL, uintptr(prSetDumpable), 0, 0, 0, 0, 0)
	if errno != 0 {
		return errno
	}
	return nil
}

func validateRunRequest(code string, input *string) error {
	if len(code) == 0 {
		return fmt.Errorf("code is empty")
	}
	if len(code) > maxCodeBytes {
		return fmt.Errorf("code is too large")
	}
	if input != nil && len(*input) > maxInputBytes {
		return fmt.Errorf("input is too large")
	}
	return nil
}

func validateTestsRequest(req *testsRequest) error {
	if err := validateRunRequest(req.Code, nil); err != nil {
		return err
	}
	if len(req.Tests) > maxTestsPerRequest {
		return fmt.Errorf("too many tests")
	}
	total := 0
	for _, test := range req.Tests {
		if test.Input != nil {
			if len(*test.Input) > maxInputBytes {
				return fmt.Errorf("test input is too large")
			}
			total += len(*test.Input)
		}
		if test.ExpectedOutput != nil {
			if len(*test.ExpectedOutput) > maxExpectedOutputBytes {
				return fmt.Errorf("expected output is too large")
			}
			total += len(*test.ExpectedOutput)
		}
		if total > maxTotalTestDataBytes {
			return fmt.Errorf("test data is too large")
		}
	}
	return nil
}

var pascalTokenPattern = regexp.MustCompile(`(?i)\b(program|uses|unit|library)\b|;`)

var safePascalDirectives = map[string]struct{}{
	"apptype": {}, "asmmode": {}, "calling": {}, "codepage": {},
	"debuginfo": {}, "denormals": {}, "extendedsyntax": {}, "excessprecision": {},
	"fputype": {}, "hint": {}, "ieeeerrors": {}, "inline": {},
	"interfaces": {}, "legacyifend": {}, "longstrings": {}, "maxfpuregisters": {},
	"minenumsize": {}, "mode": {}, "modeswitch": {}, "note": {},
	"objectivec1": {}, "openstrings": {}, "optimization": {}, "optimize": {},
	"packenum": {}, "packrecords": {}, "packset": {}, "pointermath": {},
	"rtti": {}, "scopedenums": {}, "smartlink": {}, "typedaddress": {},
	"typeinfo": {}, "warn": {}, "warning": {}, "warnings": {}, "writableconst": {},
}

var safePascalToggleDirectives = map[string]struct{}{
	"a": {}, "b": {}, "c": {}, "d": {}, "g": {}, "h": {},
	"i": {}, "j": {}, "m": {}, "p": {}, "q": {}, "r": {},
	"s": {}, "t": {}, "v": {}, "x": {},
}

func preparePascalSource(source string) (string, error) {
	if containsBlockedPascalDirective(source) {
		return "", fmt.Errorf("unsupported Pascal compiler directive")
	}
	clean := maskPascalCommentsAndStrings(source)
	tokens := pascalTokenPattern.FindAllStringIndex(clean, -1)
	if len(tokens) == 0 {
		return "uses TaskForgeSandboxGuard;\n" + source, nil
	}

	first := strings.ToLower(clean[tokens[0][0]:tokens[0][1]])
	if first == "unit" || first == "library" {
		return "", fmt.Errorf("only Pascal programs are supported")
	}

	insertionPoint := 0
	nextToken := 0
	if first == "program" {
		semicolon := -1
		for index := 1; index < len(tokens); index++ {
			if clean[tokens[index][0]:tokens[index][1]] == ";" {
				semicolon = index
				break
			}
		}
		if semicolon < 0 {
			return "", fmt.Errorf("invalid Pascal program header")
		}
		insertionPoint = tokens[semicolon][1]
		nextToken = semicolon + 1
	}

	if nextToken < len(tokens) {
		token := strings.ToLower(clean[tokens[nextToken][0]:tokens[nextToken][1]])
		if token == "unit" || token == "library" {
			return "", fmt.Errorf("only Pascal programs are supported")
		}
		if token == "uses" {
			position := tokens[nextToken][1]
			return source[:position] + " TaskForgeSandboxGuard," + source[position:], nil
		}
	}
	return source[:insertionPoint] + "\nuses TaskForgeSandboxGuard;\n" + source[insertionPoint:], nil
}

func containsBlockedPascalDirective(source string) bool {
	for _, directive := range pascalCompilerDirectives(source) {
		text := strings.TrimSpace(strings.ToLower(directive))
		if text == "" {
			continue
		}
		end := 0
		for end < len(text) {
			ch := text[end]
			if (ch < 'a' || ch > 'z') && ch != '_' {
				break
			}
			end++
		}
		if end == 0 {
			continue
		}
		command := text[:end]
		remainder := strings.TrimSpace(text[end:])
		if _, toggle := safePascalToggleDirectives[command]; toggle {
			// Single-letter compiler switches are accepted only in their +/- form.
			// File-loading forms such as {$I file}, {$L object.o}, and {$R resource}
			// never reach the compiler.
			if remainder != "+" && remainder != "-" {
				return true
			}
			continue
		}
		if _, safe := safePascalDirectives[command]; safe {
			continue
		}
		// Unknown directives are rejected fail-closed. The OJ supports language
		// and diagnostic switches, not source inclusion or linker manipulation.
		return true
	}
	return false
}

func pascalCompilerDirectives(source string) []string {
	var directives []string
	for index := 0; index < len(source); {
		switch {
		case source[index] == '\'':
			index++
			for index < len(source) {
				if source[index] != '\'' {
					index++
					continue
				}
				if index+1 < len(source) && source[index+1] == '\'' {
					index += 2
					continue
				}
				index++
				break
			}
		case index+1 < len(source) && source[index] == '/' && source[index+1] == '/':
			index += 2
			for index < len(source) && source[index] != '\n' {
				index++
			}
		case source[index] == '{':
			isDirective := index+1 < len(source) && source[index+1] == '$'
			start := index + 1
			if isDirective {
				start++
			}
			index++
			for index < len(source) && source[index] != '}' {
				index++
			}
			if isDirective && index <= len(source) {
				directives = append(directives, source[start:index])
			}
			if index < len(source) {
				index++
			}
		case index+1 < len(source) && source[index] == '(' && source[index+1] == '*':
			isDirective := index+2 < len(source) && source[index+2] == '$'
			start := index + 2
			if isDirective {
				start++
			}
			index += 2
			for index+1 < len(source) && !(source[index] == '*' && source[index+1] == ')') {
				index++
			}
			if isDirective {
				end := index
				if end > len(source) {
					end = len(source)
				}
				directives = append(directives, source[start:end])
			}
			if index+1 < len(source) {
				index += 2
			} else {
				index = len(source)
			}
		default:
			index++
		}
	}
	return directives
}

func maskPascalCommentsAndStrings(source string) string {
	data := []byte(source)
	masked := append([]byte(nil), data...)
	for index := 0; index < len(data); {
		switch {
		case data[index] == '\'':
			masked[index] = ' '
			index++
			for index < len(data) {
				masked[index] = ' '
				if data[index] == '\'' {
					if index+1 < len(data) && data[index+1] == '\'' {
						masked[index+1] = ' '
						index += 2
						continue
					}
					index++
					break
				}
				index++
			}
		case data[index] == '{':
			for index < len(data) {
				masked[index] = ' '
				if data[index] == '}' {
					index++
					break
				}
				index++
			}
		case index+1 < len(data) && data[index] == '(' && data[index+1] == '*':
			masked[index], masked[index+1] = ' ', ' '
			index += 2
			for index < len(data) {
				masked[index] = ' '
				if index+1 < len(data) && data[index] == '*' && data[index+1] == ')' {
					masked[index+1] = ' '
					index += 2
					break
				}
				index++
			}
		case index+1 < len(data) && data[index] == '/' && data[index+1] == '/':
			for index < len(data) && data[index] != '\n' {
				masked[index] = ' '
				index++
			}
		default:
			index++
		}
	}
	return string(masked)
}

func verifyPascalSandbox(path string) error {
	file, err := elf.Open(path)
	if err != nil {
		return err
	}
	defer file.Close()
	all := make([]elf.Symbol, 0, 64)
	if symbols, symbolErr := file.Symbols(); symbolErr == nil {
		all = append(all, symbols...)
	} else if !errors.Is(symbolErr, elf.ErrNoSymbols) {
		return symbolErr
	}
	if symbols, symbolErr := file.DynamicSymbols(); symbolErr == nil {
		all = append(all, symbols...)
	} else if !errors.Is(symbolErr, elf.ErrNoSymbols) {
		return symbolErr
	}
	for _, symbol := range all {
		if symbol.Section != elf.SHN_UNDEF && normalizePascalSymbol(symbol.Name) == "taskforge_pascal_sandbox_init" {
			return nil
		}
	}
	return fmt.Errorf("sandbox guard symbol is missing")
}

func normalizePascalSymbol(name string) string {
	if index := strings.IndexByte(name, '@'); index >= 0 {
		name = name[:index]
	}
	return strings.TrimSpace(name)
}

func defaultTimeMs(kind string) int {
	switch kind {
	case "cpp":
		return 3000
	case "java":
		return 12000
	case "python", "javascript", "pascal":
		return 8000
	default:
		return 8000
	}
}

func defaultMemoryMb(kind string) int {
	switch kind {
	case "java":
		return 384
	case "javascript":
		return 384
	case "python", "cpp", "pascal":
		return 256
	default:
		return 256
	}
}

func timeoutDuration(ms int) time.Duration {
	if ms <= 0 {
		ms = 1000
	}
	return time.Duration(ms)*time.Millisecond + 2*time.Second
}

func runCommand(name string, args []string, cwd string, input string, timeout time.Duration) commandResult {
	return runCommandContext(context.Background(), name, args, cwd, input, timeout)
}

func runCommandContext(parent context.Context, name string, args []string, cwd string, input string, timeout time.Duration) commandResult {
	return runCommandWithEnvContext(parent, name, args, cwd, input, timeout, nil)
}

func runCommandWithEnv(name string, args []string, cwd string, input string, timeout time.Duration, extraEnv []string) commandResult {
	return runCommandWithEnvContext(context.Background(), name, args, cwd, input, timeout, extraEnv)
}

func runCommandWithEnvContext(parent context.Context, name string, args []string, cwd string, input string, timeout time.Duration, extraEnv []string) commandResult {
	if parent == nil {
		parent = context.Background()
	}
	ctx, cancel := context.WithTimeout(parent, timeout)
	defer cancel()

	if ctx.Err() != nil {
		return commandResult{ExitCode: 124, Stderr: "Time limit exceeded", TimedOut: true}
	}
	cmd := exec.Command(name, args...)
	cmd.Dir = cwd
	cmd.Env = append(runnerChildEnvironment(), extraEnv...)
	cmd.Stdin = strings.NewReader(input)
	cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true, Pdeathsig: syscall.SIGKILL}

	outputLimit := make(chan struct{}, 1)
	onOutputLimit := func() {
		select {
		case outputLimit <- struct{}{}:
		default:
		}
	}
	stdout := &limitedBuffer{max: maxOutLen, onLimit: onOutputLimit}
	stderr := &limitedBuffer{max: maxOutLen, onLimit: onOutputLimit}
	cmd.Stdout = stdout
	cmd.Stderr = stderr

	if err := cmd.Start(); err != nil {
		return commandResult{ExitCode: 127, Stderr: friendlyRunnerError(err.Error())}
	}

	processStarted := time.Now()
	done := make(chan error, 1)
	go func() { done <- cmd.Wait() }()

	var waitErr error
	select {
	case waitErr = <-done:
	case <-outputLimit:
		if cmd.Process != nil {
			log.Printf("[TFJUDGE PROCESS TERMINATION] reason=output_limit pid=%d elapsed_ms=%d", cmd.Process.Pid, time.Since(processStarted).Milliseconds())
			_ = syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL)
			_ = cmd.Process.Kill()
		}
		<-done
		return commandResult{ExitCode: 125, Stdout: stdout.String(), Stderr: "Output limit exceeded", OutputLimited: true}
	case <-ctx.Done():
		if cmd.Process != nil {
			log.Printf("[TFJUDGE PROCESS TERMINATION] reason=time_limit_or_cancel pid=%d elapsed_ms=%d timeout_ms=%d parent_cancelled=%t", cmd.Process.Pid, time.Since(processStarted).Milliseconds(), timeout.Milliseconds(), parent.Err() != nil)
			_ = syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL)
			_ = cmd.Process.Kill()
		}
		waitErr = <-done
		_ = waitErr
		return commandResult{ExitCode: 124, Stdout: stdout.String(), Stderr: "Time limit exceeded", TimedOut: true}
	}

	exitCode := 0
	if waitErr != nil {
		var exitErr *exec.ExitError
		if errors.As(waitErr, &exitErr) {
			exitCode = exitErr.ExitCode()
		} else {
			exitCode = 1
			if stderr.buf.Len() == 0 {
				_, _ = io.WriteString(stderr, friendlyRunnerError(waitErr.Error()))
			}
		}
	}

	if stdout.exceeded || stderr.exceeded {
		return commandResult{ExitCode: 125, Stdout: stdout.String(), Stderr: "Output limit exceeded", OutputLimited: true}
	}
	var signal syscall.Signal
	var cpuTimeMs int64
	if state := cmd.ProcessState; state != nil {
		cpuTimeMs = (state.UserTime() + state.SystemTime()).Milliseconds()
		if status, ok := state.Sys().(syscall.WaitStatus); ok && status.Signaled() {
			signal = status.Signal()
			exitCode = 128 + int(signal)
		}
	}
	return commandResult{ExitCode: exitCode, Stdout: stdout.String(), Stderr: sanitizeRunnerText(stderr.String()), Signal: signal, CPUTimeMs: cpuTimeMs}
}

func javaHeapMb(memMb int) int {
	if memMb < 128 {
		memMb = 128
	}
	heap := memMb - 128
	if heap < 64 {
		heap = 64
	}
	if heap > 512 {
		heap = 512
	}
	return heap
}

func nodeHeapMb(memMb int) int {
	if memMb < 64 {
		memMb = 64
	}
	heap := memMb - 96
	if heap < 64 {
		heap = 64
	}
	if heap > 512 {
		heap = 512
	}
	return heap
}

// Compiler and preflight timeouts are terminal time-limit verdicts, not
// evidence of an invalid source. In particular a cancelled subprocess may
// also carry stderr and a nonzero exit code.
func compileTimedOutResult(command commandResult) *processResult {
	if !command.TimedOut {
		return nil
	}
	return &processResult{
		Status: "compile_time_limit", ExitCode: 124,
		Stderr: "Compilation time limit exceeded",
	}
}

func compileProgram(kind, code, cwd string, timeMs, memMb int) (*preparedProgram, *processResult) {
	return compileProgramContext(context.Background(), kind, code, cwd, timeMs, memMb)
}

func compileProgramContext(parent context.Context, kind, code, cwd string, timeMs, memMb int) (*preparedProgram, *processResult) {
	switch kind {
	case "cpp":
		src := filepath.Join(cwd, "main.cpp")
		bin := filepath.Join(cwd, "a.out")
		if err := os.WriteFile(src, []byte(code), 0o600); err != nil {
			return nil, &processResult{Status: "runtime_error", ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		res := runCommandContext(parent, "g++", []string{"-std=c++17", "-O2", "-pipe", "-static-libgcc", "-static-libstdc++", "main.cpp", "-o", "a.out"}, cwd, "", timeoutDuration(timeMs))
		if timedOut := compileTimedOutResult(res); timedOut != nil {
			return nil, timedOut
		}
		if res.ExitCode != 0 {
			msg := strings.TrimSpace(res.Stdout + res.Stderr)
			if msg == "" {
				msg = "Compilation error"
			}
			msg = sanitizeRunnerText(msg)
			return nil, &processResult{Status: "compile_error", ExitCode: res.ExitCode, Stdout: "", Stderr: "", CompileStderr: ptr(msg + "\n")}
		}
		if err := os.Chmod(bin, 0o700); err != nil {
			return nil, &processResult{Status: "runtime_error", ExitCode: 1, Stdout: "", Stderr: "Не удалось подготовить программу к запуску.", CompileStderr: nil}
		}
		return &preparedProgram{Cwd: cwd, Cmd: "./a.out"}, nil

	case "java":
		src := filepath.Join(cwd, "Main.java")
		if err := os.WriteFile(src, []byte(code), 0o600); err != nil {
			return nil, &processResult{ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		res := runCommandContext(parent, "javac", []string{"Main.java"}, cwd, "", timeoutDuration(timeMs))
		if timedOut := compileTimedOutResult(res); timedOut != nil {
			return nil, timedOut
		}
		if res.ExitCode != 0 {
			msg := strings.TrimSpace(res.Stdout + res.Stderr)
			if msg == "" {
				msg = "Compilation error"
			}
			msg = sanitizeRunnerText(msg)
			return nil, &processResult{Status: "compile_error", ExitCode: 2, Stdout: "", Stderr: "", CompileStderr: ptr(msg + "\n")}
		}
		heap := javaHeapMb(memMb)
		args := []string{"-Xms16m", fmt.Sprintf("-Xmx%dm", heap), "-XX:+UseSerialGC", "-XX:-UsePerfData", "-Djava.io.tmpdir=/tmp", "-XX:ReservedCodeCacheSize=16m", "-XX:InitialCodeCacheSize=8m", "-XX:MaxMetaspaceSize=64m", "-XX:CompressedClassSpaceSize=32m", "-XX:+ExitOnOutOfMemoryError", "Main"}
		return &preparedProgram{Cwd: cwd, Cmd: "java", Args: args}, nil

	case "javascript":
		src := filepath.Join(cwd, "main.js")
		if err := os.WriteFile(src, []byte(code), 0o600); err != nil {
			return nil, &processResult{ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		heap := nodeHeapMb(memMb)
		return &preparedProgram{Cwd: cwd, Cmd: "node", Args: []string{fmt.Sprintf("--max-old-space-size=%d", heap), "main.js"}}, nil

	case "python":
		src := filepath.Join(cwd, "main.py")
		if err := os.WriteFile(src, []byte(code), 0o600); err != nil {
			return nil, &processResult{ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		res := runCommandContext(parent, "python3", []string{"-I", "-B", "-m", "py_compile", "main.py"}, cwd, "", timeoutDuration(timeMs))
		if timedOut := compileTimedOutResult(res); timedOut != nil {
			return nil, timedOut
		}
		if res.ExitCode != 0 {
			msg := strings.TrimSpace(res.Stdout + res.Stderr)
			if msg == "" {
				msg = "Python syntax error"
			}
			msg = sanitizeRunnerText(msg)
			return nil, &processResult{Status: "compile_error", ExitCode: res.ExitCode, Stdout: "", Stderr: "", CompileStderr: ptr(msg + "\n")}
		}
		return &preparedProgram{Cwd: cwd, Cmd: "python3", Args: []string{"-I", "-B", "main.py"}}, nil

	case "pascal":
		preparedSource, prepareErr := preparePascalSource(code)
		if prepareErr != nil {
			message := prepareErr.Error()
			return nil, &processResult{Status: "policy_error", ExitCode: 126, Stdout: "", Stderr: "Решение отклонено системой безопасности.", CompileStderr: &message}
		}
		src := filepath.Join(cwd, "main.pas")
		bin := filepath.Join(cwd, "main")
		if err := os.WriteFile(src, []byte(preparedSource), 0o600); err != nil {
			return nil, &processResult{ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		res := runCommandContext(parent, "fpc", []string{"main.pas", "-O2", "-vw", "-Xs-", "-Fu/opt/taskforge/pascal-guard", "-omain"}, cwd, "", timeoutDuration(timeMs))
		if timedOut := compileTimedOutResult(res); timedOut != nil {
			return nil, timedOut
		}
		if res.ExitCode != 0 {
			msg := strings.TrimSpace(res.Stdout + res.Stderr)
			if msg == "" {
				msg = "Compiler produced no output"
			}
			msg = sanitizeRunnerText(msg)
			return nil, &processResult{Status: "compile_error", ExitCode: 2, Stdout: "", Stderr: "Compilation error:\n" + msg + "\n", CompileStderr: ptr(msg + "\n")}
		}
		if err := verifyPascalSandbox(bin); err != nil {
			log.Printf("pascal-runner failed to verify linked sandbox: %v", err)
			return nil, &processResult{Status: "policy_error", ExitCode: 126, Stdout: "", Stderr: "Решение отклонено системой безопасности.", CompileStderr: nil}
		}
		if err := os.Chmod(bin, 0o500); err != nil {
			return nil, &processResult{Status: "runtime_error", ExitCode: 1, Stdout: "", Stderr: "Не удалось подготовить программу к запуску.", CompileStderr: nil}
		}
		return &preparedProgram{Cwd: cwd, Cmd: "./main"}, nil

	case "pascalabc":
		src := filepath.Join(cwd, "main.pas")
		if err := os.WriteFile(src, []byte(code), 0o600); err != nil {
			return nil, &processResult{ExitCode: 1, Stderr: sanitizeRunnerText(err.Error()), CompileStderr: nil}
		}
		compiler := env("PABCNETC", "/opt/pabcnetc/pabcnetc.exe")
		res := runCommandContext(parent, "mono", []string{compiler, src}, cwd, "", timeoutDuration(timeMs))
		if timedOut := compileTimedOutResult(res); timedOut != nil {
			return nil, timedOut
		}
		if res.ExitCode != 0 {
			msg := strings.TrimSpace(res.Stdout + res.Stderr)
			if msg == "" {
				msg = "PascalABC.NET compiler produced no output"
			}
			msg = sanitizeRunnerText(msg)
			return nil, &processResult{Status: "compile_error", ExitCode: 2, Stdout: "", Stderr: "Compilation error:\n" + msg + "\n", CompileStderr: ptr(msg + "\n")}
		}
		exe := filepath.Join(cwd, "main.exe")
		if _, err := os.Stat(exe); err != nil {
			matches, _ := filepath.Glob(filepath.Join(cwd, "*.exe"))
			if len(matches) == 0 {
				msg := sanitizeRunnerText(strings.TrimSpace(res.Stdout + res.Stderr + "\ncompile succeeded but no .exe produced"))
				return nil, &processResult{Status: "compile_error", ExitCode: 2, Stderr: "Compilation error:\n" + msg + "\n", CompileStderr: ptr(msg + "\n")}
			}
			exe = matches[0]
		}
		if err := os.Chmod(exe, 0o500); err != nil {
			return nil, &processResult{Status: "runtime_error", ExitCode: 1, Stderr: "Не удалось подготовить программу к запуску."}
		}
		return &preparedProgram{Cwd: cwd, Cmd: "mono", Args: []string{exe}}, nil
	default:
		return nil, &processResult{Status: "runtime_error", ExitCode: 1, Stderr: "Unsupported runner kind: " + kind}
	}
}

func executeProgram(kind string, p *preparedProgram, input string, timeMs int) processResult {
	return executeProgramContext(context.Background(), kind, p, input, timeMs)
}

func executeProgramContext(parent context.Context, kind string, p *preparedProgram, input string, timeMs int) processResult {
	extraEnv, err := sandboxRuntimeEnvironment(kind, timeMs)
	if err != nil {
		log.Printf("%s-runner sandbox assets are unavailable: %v", kind, err)
		return processResult{Status: "policy_error", ExitCode: 126, Stdout: "", Stderr: "Решение отклонено системой безопасности.", CompileStderr: nil}
	}
	extraEnv = append(extraEnv, p.Env...)
	res := runCommandWithEnvContext(parent, p.Cmd, p.Args, p.Cwd, input, time.Duration(timeMs)*time.Millisecond, extraEnv)
	cpuSeconds := (timeMs+999)/1000 + 2
	for _, entry := range extraEnv {
		if value, found := strings.CutPrefix(entry, "TASKFORGE_LIMIT_CPU_SECONDS="); found {
			if parsed, err := strconv.Atoi(value); err == nil && parsed > 0 {
				cpuSeconds = parsed
			}
		}
	}
	status, diagnostic := programTermination(res, cpuSeconds, parent.Err() == context.DeadlineExceeded)
	if diagnostic != "" {
		if res.Stderr != "" {
			res.Stderr += "\n"
		}
		res.Stderr += diagnostic
	}
	return processResult{Status: status, ExitCode: res.ExitCode, Stdout: res.Stdout, Stderr: friendlyRunnerError(res.Stderr), CompileStderr: nil}
}

// A student's numeric exit code (including 124 or 137) is not a timeout.
// Only the runner's deadline or kernel wait status can establish the cause.
func programTermination(res commandResult, cpuSeconds int, batchExpired bool) (string, string) {
	if res.OutputLimited {
		return "output_limit", ""
	}
	if res.TimedOut {
		if batchExpired {
			return "batch_time_limit", "Batch time limit exceeded"
		}
		return "time_limit", ""
	}
	if res.Signal == syscall.SIGXCPU || (res.Signal == syscall.SIGKILL && res.CPUTimeMs >= int64(cpuSeconds)*1000-100) {
		return "cpu_limit", "CPU time limit exceeded"
	}
	switch res.Signal {
	case syscall.SIGSEGV:
		return "runtime_error", "Segmentation fault (SIGSEGV)"
	case syscall.SIGFPE:
		return "runtime_error", "Arithmetic fault (SIGFPE)"
	case syscall.SIGABRT:
		return "runtime_error", "Program aborted (SIGABRT)"
	case syscall.SIGILL:
		return "runtime_error", "Illegal instruction (SIGILL)"
	case syscall.SIGXFSZ:
		return "runtime_error", "File size limit exceeded (SIGXFSZ)"
	case syscall.SIGSYS:
		return "runtime_error", "Disallowed system call (SIGSYS)"
	case syscall.SIGKILL:
		return "runtime_error", "Process killed (SIGKILL); cause unknown"
	case 0:
		if res.ExitCode == 0 {
			return "ok", ""
		}
		return "runtime_error", fmt.Sprintf("Program exited with code %d", res.ExitCode)
	default:
		return "runtime_error", fmt.Sprintf("Process terminated by signal %d", res.Signal)
	}
}

func beginRunnerProgress(w http.ResponseWriter) {
	w.Header().Set("Content-Type", "application/x-ndjson; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
}

func writeRunnerProgress(w http.ResponseWriter, value any) {
	_ = json.NewEncoder(w).Encode(value)
	if flusher, ok := w.(http.Flusher); ok {
		flusher.Flush()
	}
}

func writeRunnerTestProgress(w http.ResponseWriter, testIndex int, passed bool) {
	writeRunnerProgress(w, map[string]any{"kind": "test", "testIndex": testIndex, "passed": passed})
}

func writeRunnerTestBatchResponse(w http.ResponseWriter, streaming bool, results []testResult, stoppedAfterFirstFailure bool) {
	if streaming {
		writeRunnerProgress(w, map[string]any{"results": results, "stoppedAfterFirstFailure": stoppedAfterFirstFailure})
		return
	}
	sendJSON(w, http.StatusOK, map[string]any{"results": results, "stoppedAfterFirstFailure": stoppedAfterFirstFailure})
}

func sendJSON(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(v)
}

func decodeJSON(r *http.Request, v any) error {
	defer r.Body.Close()
	data, err := io.ReadAll(io.LimitReader(r.Body, maxRequestBytes+1))
	if err != nil {
		return err
	}
	if len(data) > maxRequestBytes {
		return fmt.Errorf("request body is too large")
	}
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.DisallowUnknownFields()
	if err := dec.Decode(v); err != nil {
		return err
	}
	if err := dec.Decode(&struct{}{}); err != io.EOF {
		if err == nil {
			return fmt.Errorf("request body contains multiple JSON values")
		}
		return err
	}
	return nil
}

func taskforgeDebugLogsEnabled() bool {
	v := strings.ToLower(strings.TrimSpace(os.Getenv("TASKFORGE_DEBUG_LOGS")))
	return v == "1" || v == "true" || v == "yes" || v == "on" || v == "debug"
}

type taskforgeStatusWriter struct {
	http.ResponseWriter
	status int
	bytes  int
}

func (w *taskforgeStatusWriter) WriteHeader(code int) {
	if w.status != 0 {
		return
	}
	w.status = code
	w.ResponseWriter.WriteHeader(code)
}

func (w *taskforgeStatusWriter) Write(p []byte) (int, error) {
	if w.status == 0 {
		w.WriteHeader(http.StatusOK)
	}
	n, err := w.ResponseWriter.Write(p)
	w.bytes += n
	return n, err
}

func taskforgeDebugMiddleware(service string, next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		start := time.Now()
		traceID := fmt.Sprintf("%s-%d", service, time.Now().UnixNano())
		log.Printf("[TFDBG RUNNER IN START] trace=%s service=%s content_length=%d", traceID, service, r.ContentLength)
		sw := &taskforgeStatusWriter{ResponseWriter: w}
		next.ServeHTTP(sw, r)
		if sw.status == 0 {
			sw.status = http.StatusOK
		}
		log.Printf("[TFDBG RUNNER IN END] trace=%s service=%s status=%d duration=%s response_bytes=%d", traceID, service, sw.status, time.Since(start), sw.bytes)
	})
}

func main() {
	kind := env("RUNNER_KIND", "cpp")
	port := env("PORT", "8080")
	if err := hardenRunnerProcess(); err != nil {
		log.Fatalf("%s-runner failed to protect its service process: %v", kind, err)
	}
	if err := policyAttestationReady(); err != nil {
		log.Fatalf("%s-runner code analyzer verification key is unavailable: %v", kind, err)
	}
	if err := pascalSandboxAssets(); err != nil {
		log.Fatalf("%s-runner sandbox assets are unavailable: %v", kind, err)
	}
	// One active submission per container prevents cross-submission /proc and /tmp interference.
	withJobSlot := func(w http.ResponseWriter, r *http.Request, action func()) {
		select {
		case runnerJobSlots <- struct{}{}:
			defer func() { <-runnerJobSlots }()
			action()
		case <-r.Context().Done():
			sendJSON(w, http.StatusRequestTimeout, map[string]any{"message": "request cancelled"})
		}
	}

	startInteractiveServer(kind)

	mux := http.NewServeMux()
	mux.HandleFunc("/health", func(w http.ResponseWriter, r *http.Request) {
		sendJSON(w, http.StatusOK, map[string]any{"ok": true, "service": kind + "-runner", "runtime": "go", "go": runtime.Version()})
	})
	mux.HandleFunc("/ready", func(w http.ResponseWriter, r *http.Request) {
		if err := policyAttestationReady(); err != nil {
			sendJSON(w, http.StatusServiceUnavailable, map[string]any{"ok": false})
			return
		}
		if err := pascalSandboxAssets(); err != nil {
			sendJSON(w, http.StatusServiceUnavailable, map[string]any{"ok": false})
			return
		}
		if err := imageModeReady(); err != nil {
			sendJSON(w, http.StatusServiceUnavailable, map[string]any{"ok": false})
			return
		}
		sendJSON(w, http.StatusOK, map[string]any{"ok": true})
	})
	mux.HandleFunc("/run", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		var req runRequest
		if err := decodeJSON(r, &req); err != nil {
			sendJSON(w, http.StatusBadRequest, map[string]any{"message": err.Error()})
			return
		}
		if err := validateRunRequest(req.Code, req.Input); err != nil {
			sendJSON(w, http.StatusBadRequest, map[string]any{"message": err.Error()})
			return
		}
		if err := verifyPolicyAttestation(kind, "standard", req.Code, req.Attestation); err != nil {
			log.Printf("%s-runner rejected unattested source: %T", kind, err)
			sendJSON(w, http.StatusForbidden, map[string]any{"status": "policy_error", "message": "Решение не прошло обязательную проверку безопасности."})
			return
		}
		withJobSlot(w, r, func() {
			executionKind := kind
			if kind == "pascal" {
				executionKind = normalizePascalRuntime(req.Runtime)
			}
			timeMs := boundedIntValue(req.TimeLimitMs, defaultTimeMs(kind), minTimeLimitMs, maxTimeLimitMs)
			memMb := boundedIntValue(req.MemoryLimitMb, defaultMemoryMb(kind), minMemoryLimitMb, maxMemoryLimitMb)
			dir, err := os.MkdirTemp("", "taskforge-"+kind+"-")
			if err != nil {
				sendJSON(w, http.StatusInternalServerError, map[string]any{"message": sanitizeRunnerText(err.Error())})
				return
			}
			defer os.RemoveAll(dir)
			program, compileErr := compileProgramContext(r.Context(), executionKind, req.Code, dir, timeMs, memMb)
			if compileErr != nil {
				sendJSON(w, http.StatusOK, sanitizeProcessResult(compileErr))
				return
			}
			sendJSON(w, http.StatusOK, executeProgramContext(r.Context(), executionKind, program, strValue(req.Input), timeMs))
		})
	})

	testHandler := func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		var req testsRequest
		if err := decodeJSON(r, &req); err != nil {
			sendJSON(w, http.StatusBadRequest, map[string]any{"message": err.Error()})
			return
		}
		if err := validateTestsRequest(&req); err != nil {
			sendJSON(w, http.StatusBadRequest, map[string]any{"message": err.Error()})
			return
		}
		if err := verifyPolicyAttestation(kind, "standard", req.Code, req.Attestation); err != nil {
			log.Printf("%s-runner rejected unattested source: %T", kind, err)
			sendJSON(w, http.StatusForbidden, map[string]any{"status": "policy_error", "message": "Решение не прошло обязательную проверку безопасности."})
			return
		}
		streamProgress := r.URL.Query().Get("stream") == "1"
		withJobSlot(w, r, func() {
			executionKind := kind
			if kind == "pascal" {
				executionKind = normalizePascalRuntime(req.Runtime)
			}
			timeMs := boundedIntValue(req.TimeLimitMs, defaultTimeMs(kind), minTimeLimitMs, maxTimeLimitMs)
			memMb := boundedIntValue(req.MemoryLimitMb, defaultMemoryMb(kind), minMemoryLimitMb, maxMemoryLimitMb)
			if streamProgress {
				beginRunnerProgress(w)
				writeRunnerProgress(w, map[string]any{"kind": "stage", "stage": "compiling"})
			}
			log.Printf("[TFJUDGE BATCH START] runner=%s tests=%d time_limit_ms=%d memory_limit_mb=%d", kind, len(req.Tests), timeMs, memMb)
			batchStarted := time.Now()
			dir, err := os.MkdirTemp("", "taskforge-"+kind+"-tests-")
			if err != nil {
				sendJSON(w, http.StatusInternalServerError, map[string]any{"message": sanitizeRunnerText(err.Error())})
				return
			}
			defer os.RemoveAll(dir)
			program, compileErr := compileProgramContext(r.Context(), executionKind, req.Code, dir, timeMs, memMb)
			results := make([]testResult, 0, len(req.Tests))
			previewLimit := testBatchPreviewLimit(len(req.Tests))
			if compileErr != nil {
				compileErr = sanitizeProcessResult(compileErr)
				given, expected, hidden := "", "", false
				if len(req.Tests) > 0 {
					given = strValue(req.Tests[0].Input)
					expected = strValue(req.Tests[0].ExpectedOutput)
					hidden = req.Tests[0].IsHidden
				}
				results = append(results, scrubHiddenResult(testResult{Input: previewCaseTextWithLimit(given, previewLimit), ExpectedOutput: previewCaseTextWithLimit(expected, previewLimit), ActualOutput: previewCaseTextWithLimit(compileErr.Stdout, previewLimit), Passed: false, Status: compileErr.Status, ExitCode: compileErr.ExitCode, Stderr: previewCaseTextWithLimit(compileErr.Stderr, previewLimit), CompileStderr: previewCompilerDiagnostic(compileErr.CompileStderr, previewLimit), Hidden: hidden}))
				if streamProgress {
					writeRunnerTestProgress(w, 1, false)
				}
				writeRunnerTestBatchResponse(w, streamProgress, results, false)
				return
			}
			if streamProgress {
				writeRunnerProgress(w, map[string]any{"kind": "stage", "stage": "testing"})
			}
			batchContext, cancelBatch := context.WithTimeout(r.Context(), maxBatchDuration)
			defer cancelBatch()
			stoppedAfterFirstFailure := false
			for testIndex, t := range req.Tests {
				given := strValue(t.Input)
				expected := strValue(t.ExpectedOutput)
				if batchContext.Err() != nil {
					results = append(results, scrubHiddenResult(testResult{Input: previewCaseTextWithLimit(given, previewLimit), ExpectedOutput: previewCaseTextWithLimit(expected, previewLimit), ActualOutput: "", Passed: false, Status: "batch_time_limit", ExitCode: 124, Stderr: "Batch time limit exceeded", CompileStderr: nil, Hidden: t.IsHidden}))
					if streamProgress {
						writeRunnerTestProgress(w, testIndex+1, false)
					}
					break
				}
				caseStarted := time.Now()
				run := executeProgramContext(batchContext, executionKind, program, given, timeMs)
				passed := run.Status == "ok" && run.ExitCode == 0 && normalizeOutputForComparison(run.Stdout) == normalizeOutputForComparison(expected)
				results = append(results, scrubHiddenResult(testResult{Input: previewCaseTextWithLimit(given, previewLimit), ExpectedOutput: previewCaseTextWithLimit(expected, previewLimit), ActualOutput: previewCaseTextWithLimit(run.Stdout, previewLimit), Passed: passed, Status: run.Status, ExitCode: run.ExitCode, Stderr: previewCaseTextWithLimit(run.Stderr, previewLimit), CompileStderr: run.CompileStderr, Hidden: t.IsHidden}))
				if streamProgress {
					writeRunnerTestProgress(w, testIndex+1, passed)
				}
				log.Printf("[TFJUDGE CASE END] runner=%s test_index=%d status=%s exit_code=%d duration_ms=%d stdout_bytes=%d stderr_bytes=%d passed=%t", kind, testIndex, run.Status, run.ExitCode, time.Since(caseStarted).Milliseconds(), len(run.Stdout), len(run.Stderr), passed)
				if !passed {
					stoppedAfterFirstFailure = testIndex < len(req.Tests)-1
					break
				}
				if batchContext.Err() != nil {
					break
				}
			}
			log.Printf("[TFJUDGE BATCH END] runner=%s completed_tests=%d requested_tests=%d duration_ms=%d cancelled=%t", kind, len(results), len(req.Tests), time.Since(batchStarted).Milliseconds(), batchContext.Err() != nil)
			writeRunnerTestBatchResponse(w, streamProgress, results, stoppedAfterFirstFailure)
		})
	}
	mux.HandleFunc("/run/tests", testHandler)
	mux.HandleFunc("/run-tests", testHandler)
	registerImageRoutes(mux, kind)

	handler := http.Handler(mux)
	if taskforgeDebugLogsEnabled() {
		handler = taskforgeDebugMiddleware(kind+"-runner", handler)
	}
	server := &http.Server{
		Addr:              ":" + port,
		Handler:           handler,
		ReadHeaderTimeout: 10 * time.Second,
		ReadTimeout:       20 * time.Second,
		WriteTimeout:      10 * time.Minute,
		IdleTimeout:       30 * time.Second,
		MaxHeaderBytes:    32 << 10,
	}
	log.Printf("%s-runner listening on :%s", kind, port)
	if err := server.ListenAndServe(); err != nil && err != http.ErrServerClosed {
		log.Fatal(err)
	}
}

func _unused() {
	_, _ = strconv.Atoi("0")
}
