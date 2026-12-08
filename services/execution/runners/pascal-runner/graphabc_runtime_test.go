package main

import (
	"bytes"
	"context"
	"image/png"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func TestPascalImageSandboxWakeupAndNetworkBoundary(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("seccomp requires Linux")
	}
	if _, err := exec.LookPath("gcc"); err != nil {
		t.Skip("gcc is unavailable")
	}
	dir := t.TempDir()
	preload := filepath.Join(dir, "sandbox.so")
	compile := exec.Command("gcc", "-shared", "-fPIC", "-O2", "-Wall", "-Wextra", "-Werror",
		"-o", preload, "security/sandbox_preload.c")
	if output, err := compile.CombinedOutput(); err != nil {
		t.Fatalf("compile production preload: %v\n%s", err, output)
	}
	const probe = `#include <errno.h>
#include <stdio.h>
#include <sys/socket.h>
#include <unistd.h>
int main(void) {
  int fds[2]; char value = 0;
  if (pipe(fds) != 0) return 1;
  if (write(fds[1], "x", 1) != 1 || read(fds[0], &value, 1) != 1 || value != 'x') return 2;
  close(fds[0]); close(fds[1]);
  if (socketpair(AF_UNIX, SOCK_STREAM, 0, fds) != 0) return 3;
  if (write(fds[1], "y", 1) != 1 || read(fds[0], &value, 1) != 1 || value != 'y') return 4;
  close(fds[0]); close(fds[1]);
  errno = 0;
  if (socket(AF_INET, SOCK_STREAM, 0) != -1 || errno != EPERM) return 5;
  errno = 0;
  if (socket(AF_INET6, SOCK_STREAM, 0) != -1 || errno != EPERM) return 6;
  puts("local-wakeup-only");
  return 0;
}`
	source := filepath.Join(dir, "wakeup.c")
	binary := filepath.Join(dir, "wakeup")
	if err := os.WriteFile(source, []byte(probe), 0o600); err != nil {
		t.Fatal(err)
	}
	if output, err := exec.Command("gcc", "-O2", "-Wall", "-Wextra", "-Werror", "-o", binary, source).CombinedOutput(); err != nil {
		t.Fatalf("compile wakeup probe: %v\n%s", err, output)
	}
	t.Setenv("TASKFORGE_SANDBOX_PRELOAD", preload)
	env, err := imageMode_sandboxRuntimeEnvironment(3)
	if err != nil {
		t.Fatal(err)
	}
	result := imageMode_runCommand(binary, nil, dir, "", 3, env)
	if result.ExitCode != 0 || strings.TrimSpace(result.Stdout) != "local-wakeup-only" {
		t.Fatalf("image sandbox boundary failed (exit %d): %s %s", result.ExitCode, result.Stdout, result.Stderr)
	}
}

// The optional Docker graphics gate executes this against the packaged toolchain
// as the runtime UID. Ordinary builds do not require graphics; an explicitly
// requested graphics gate must really render and must never silently skip.
func TestGraphABCImageSandboxRuntime(t *testing.T) {
	required := os.Getenv("TASKFORGE_REQUIRE_GRAPHABC") == "1"
	if !required {
		t.Skip("optional graphics gate: set TASKFORGE_REQUIRE_GRAPHABC=1 to enable")
	}
	missing := func(message string) {
		t.Helper()
		if required {
			t.Fatal(message)
		}
		t.Skip(message)
	}
	for _, tool := range []string{"mono", "mcs", "Xvfb", "openbox", "xdotool", "convert"} {
		if _, err := exec.LookPath(tool); err != nil {
			missing("GraphABC runtime tool is unavailable: " + tool)
		}
	}
	if _, err := os.Stat(imageMode_env("PABCNETC", "/opt/pabcnetc/pabcnetc.exe")); err != nil {
		missing("PascalABC.NET compiler is unavailable")
	}
	if _, err := imageMode_sandboxPreloadPath(); err != nil {
		missing("production image sandbox preload is unavailable")
	}
	if os.Geteuid() == 0 {
		t.Fatal("GraphABC image smoke must run as the unprivileged runtime UID")
	}

	t.Run("GraphABCProducesPNG", func(t *testing.T) {
		dir := t.TempDir()
		source := `uses GraphABC;
begin
  SetWindowSize(160, 120);
  ClearWindow(clWhite);
  SetBrushColor(clRed);
  SetPenColor(clRed);
  Rectangle(20, 20, 140, 100);
  SaveWindow('out.png');
  Halt;
end.`
		output, executable, code := imageMode_compilePascal(source, dir, 20)
		if code != 0 {
			t.Fatalf("GraphABC compilation failed (exit %d): %s", code, output)
		}
		result := imageMode_captureExecutable("mono", []string{executable}, dir, "", 12)
		if len(result.PNG) == 0 {
			t.Fatalf("guarded GraphABC rendering failed: %s\n%s", result.Err, result.Stderr)
		}
		img, err := png.Decode(bytes.NewReader(result.PNG))
		if err != nil {
			t.Fatalf("GraphABC output is not a PNG: %v", err)
		}
		if img.Bounds().Dx() != 160 || img.Bounds().Dy() != 120 {
			t.Fatalf("unexpected GraphABC image dimensions: %v", img.Bounds())
		}
		r, g, b, _ := img.At(80, 60).RGBA()
		if r < 60000 || g > 1000 || b > 1000 {
			t.Fatalf("GraphABC did not draw the red rectangle: %d %d %d", r, g, b)
		}
	})

	t.Run("GraphABCVisibleWindowWithoutSave", func(t *testing.T) {
		dir := t.TempDir()
		source := `uses GraphABC;
begin
  SetWindowSize(200, 200);
  SetBrushColor(clBlue);
  Rectangle(20, 20, 140, 140);
  Sleep(3000);
end.`
		output, executable, code := imageMode_compilePascal(source, dir, 20)
		if code != 0 {
			t.Fatalf("GraphABC compilation failed (exit %d): %s", code, output)
		}
		result := imageMode_captureExecutable("mono", []string{executable}, dir, "", 8)
		if len(result.PNG) == 0 {
			t.Fatalf("GraphABC window capture failed: %s\n%s", result.Err, result.Stderr)
		}
		img, err := png.Decode(bytes.NewReader(result.PNG))
		if err != nil {
			t.Fatalf("window capture is not a PNG: %v", err)
		}
		bluePixels := 0
		bounds := img.Bounds()
		for y := bounds.Min.Y; y < bounds.Max.Y; y++ {
			for x := bounds.Min.X; x < bounds.Max.X; x++ {
				r, g, b, _ := img.At(x, y).RGBA()
				if b > 60000 && r < 1000 && g < 1000 {
					bluePixels++
				}
			}
		}
		if bluePixels < 100 {
			t.Fatalf("window capture did not contain the blue drawing: %d pixels", bluePixels)
		}
	})

	t.Run("IPv4AndIPv6RemainBlocked", func(t *testing.T) {
		dir := t.TempDir()
		source := filepath.Join(dir, "NetworkProbe.cs")
		executable := filepath.Join(dir, "NetworkProbe.exe")
		// Probe native syscalls as well as managed sockets: runtime compatibility
		// must not silently relax the kernel-enforced boundary for submitted code.
		const probe = `using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
class NetworkProbe {
  [DllImport("libc", SetLastError=true)]
  static extern int socket(int domain, int type, int protocol);
  static int Main() {
    foreach (int domain in new int[] { 2, 10 }) {
      if (socket(domain, 1, 0) != -1 || Marshal.GetLastWin32Error() != 1)
        return 10 + domain;
    }
    foreach (AddressFamily family in new AddressFamily[] {
        AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 }) {
      try {
        using (var s = new Socket(family, SocketType.Stream, ProtocolType.Tcp)) {}
        return 30;
      } catch (SocketException error) {
        if (error.SocketErrorCode != SocketError.AccessDenied) return 31;
      }
    }
    Console.WriteLine("network-denied");
    return 0;
  }
}`
		if err := os.WriteFile(source, []byte(probe), 0o600); err != nil {
			t.Fatal(err)
		}
		ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		defer cancel()
		compile := exec.CommandContext(ctx, "mcs", "-out:"+executable, source)
		compile.Env = imageMode_runnerChildEnvironment()
		if output, err := compile.CombinedOutput(); err != nil {
			t.Fatalf("failed to compile network probe: %v\n%s", err, output)
		}
		env, err := imageMode_sandboxRuntimeEnvironment(5)
		if err != nil {
			t.Fatal(err)
		}
		result := imageMode_runCommand("mono", []string{executable}, dir, "", 5, env)
		if result.ExitCode != 0 || strings.TrimSpace(result.Stdout) != "network-denied" {
			t.Fatalf("network boundary failed (exit %d): %s %s", result.ExitCode, result.Stdout, result.Stderr)
		}
	})
}
