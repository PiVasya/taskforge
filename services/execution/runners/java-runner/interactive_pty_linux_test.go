package main

import (
	"bufio"
	"context"
	"errors"
	"io"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"testing"
	"time"
)

func TestInteractivePTYInputAndReap(t *testing.T) {
	master, slave, err := openInteractivePTY(90, 25)
	if err != nil {
		t.Fatal(err)
	}
	defer master.Close()
	defer slave.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "/bin/sh", "-c", "printf 'READY\\n'; read x; printf 'GOT:%s\\n' \"$x\"")
	cmd.Stdin, cmd.Stdout, cmd.Stderr = slave, slave, slave
	cmd.SysProcAttr = interactiveProcessAttributes()
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	_ = slave.Close()
	if err := master.SetReadDeadline(time.Now().Add(time.Second)); err != nil {
		t.Fatal(err)
	}
	reader := bufio.NewReader(master)
	if text, err := reader.ReadString('\n'); err != nil || !strings.Contains(text, "READY") {
		t.Fatalf("prompt: %q %v", text, err)
	}
	if _, err := io.WriteString(master, "hello\n"); err != nil {
		t.Fatal(err)
	}
	if err := cmd.Wait(); err != nil {
		t.Fatal(err)
	}
	data, _ := io.ReadAll(reader)
	if !strings.Contains(string(data), "GOT:hello") {
		t.Fatalf("output: %q", data)
	}
	if _, err := os.Stat("/proc/" + strconv.Itoa(cmd.Process.Pid)); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("process not reaped: %v", err)
	}
}

func TestInteractivePTYStopAndTimeoutReap(t *testing.T) {
	for _, timeout := range []bool{false, true} {
		master, slave, err := openInteractivePTY(90, 25)
		if err != nil {
			t.Fatal(err)
		}
		ctx, cancel := context.WithTimeout(context.Background(), 100*time.Millisecond)
		cmd := exec.CommandContext(ctx, "/bin/sleep", "10")
		cmd.Stdin, cmd.Stdout, cmd.Stderr = slave, slave, slave
		cmd.SysProcAttr = interactiveProcessAttributes()
		if err := cmd.Start(); err != nil {
			t.Fatal(err)
		}
		_ = slave.Close()
		if !timeout {
			if err := cmd.Process.Kill(); err != nil {
				t.Fatal(err)
			}
		}
		if err := cmd.Wait(); err == nil {
			t.Fatal("expected terminated process")
		}
		cancel()
		_ = master.Close()
		if _, err := os.Stat("/proc/" + strconv.Itoa(cmd.Process.Pid)); !errors.Is(err, os.ErrNotExist) {
			t.Fatalf("process not reaped: %v", err)
		}
	}
}

func TestInteractiveLineRejectsOversize(t *testing.T) {
	r := bufio.NewReaderSize(strings.NewReader(strings.Repeat("x", 1024)), 16)
	if _, err := readInteractiveLine(r, 128); err == nil {
		t.Fatal("oversized message accepted")
	}
}
