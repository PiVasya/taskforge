package main

import (
	"context"
	"os/exec"
	"syscall"
	"testing"
	"time"
)

// Exercise the interactive environment and actual sandbox, including the
// duplicate CPU limit supplied by the normal runtime configuration.
func TestInteractiveCPUBudgetDoesNotCountWaiting(t *testing.T) {
	preload := buildSandboxPreload(t)
	t.Setenv("TASKFORGE_SANDBOX_PRELOAD", preload)
	env, err := interactiveEnvironment("python", &preparedProgram{Env: []string{"TASKFORGE_LIMIT_CPU_SECONDS=99"}}, 120000)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 25*time.Second)
	defer cancel()
	start := time.Now()
	waiting := exec.CommandContext(ctx, "python3", "-c", "import time; time.sleep(6); print('completed')")
	waiting.Env = env
	if output, err := waiting.CombinedOutput(); err != nil {
		t.Fatalf("waiting consumed the CPU budget: %v: %s", err, output)
	}
	if time.Since(start) < 5*time.Second {
		t.Fatal("waiting program completed too early to test the CPU limit")
	}
	busy := exec.CommandContext(ctx, "python3", "-c", "while True: pass")
	busy.Env = env
	output, err := busy.CombinedOutput()
	exit, ok := err.(*exec.ExitError)
	if !ok || ctx.Err() != nil {
		t.Fatalf("busy program was not stopped by its CPU limit: %v: %s", err, output)
	}
	status, ok := exit.Sys().(syscall.WaitStatus)
	if !ok || !status.Signaled() || status.Signal() != syscall.SIGKILL {
		t.Fatalf("unexpected busy-program exit: %v: %s", err, output)
	}
	cpu := busy.ProcessState.UserTime() + busy.ProcessState.SystemTime()
	if cpu < 4*time.Second || cpu > 6*time.Second {
		t.Fatalf("CPU time %s is outside the expected 5-second budget", cpu)
	}
}
