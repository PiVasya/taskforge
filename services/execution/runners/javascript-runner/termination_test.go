package main

import (
	"context"
	"testing"
	"time"
)

func TestProgramTerminationReportsObservedCause(t *testing.T) {
	for _, tt := range []struct {
		name, script, expected string
		timeout                time.Duration
	}{
		{"normal", "exit 0", "ok", 3 * time.Second},
		{"ordinary exit 124", "exit 124", "runtime_error", 3 * time.Second},
		{"ordinary exit 137", "exit 137", "runtime_error", 3 * time.Second},
		{"unknown SIGKILL", "kill -KILL $$", "runtime_error", 3 * time.Second},
		{"wall timeout", "while :; do :; done", "time_limit", 100 * time.Millisecond},
		{"CPU timeout", "ulimit -t 1; while :; do :; done", "cpu_limit", 15 * time.Second},
	} {
		t.Run(tt.name, func(t *testing.T) {
			result := runCommandWithEnvContext(context.Background(), "/bin/sh", []string{"-c", tt.script}, "", "", tt.timeout, nil)
			status, diagnostic := programTermination(result, 1, false)
			if status != tt.expected {
				t.Fatalf("got %s, expected %s: %+v (%s)", status, tt.expected, result, diagnostic)
			}
		})
	}
}
