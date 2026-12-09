package main

import (
	"syscall"
	"testing"
)

func TestInteractiveTerminationReason(t *testing.T) {
	for _, tt := range []struct {
		code, signal        int
		cpuMs               int64
		requested, expected string
	}{
		{0, 0, 0, "", "completed"},
		{137, 0, 5000, "", "runtime_error"},
		{137, int(syscall.SIGKILL), 4999, "", "cpu_limit"},
		{137, int(syscall.SIGKILL), 100, "", "killed"},
		{137, int(syscall.SIGKILL), 100, "stopped", "stopped"},
		{137, int(syscall.SIGKILL), 100, "time_limit", "time_limit"},
		{137, int(syscall.SIGKILL), 100, "output_limit", "output_limit"},
		{130, int(syscall.SIGINT), 100, "", "interrupted"},
		{139, int(syscall.SIGSEGV), 100, "", "segmentation_fault"},
		{0, 0, 100, "time_limit", "completed"},
	} {
		if actual := interactiveExitReason(tt.code, tt.signal, tt.cpuMs, tt.requested); actual != tt.expected {
			t.Errorf("%+v: got %s", tt, actual)
		}
	}
}
