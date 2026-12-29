package main

import (
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestHostMetricsCountersAndTemperature(t *testing.T) {
	root := t.TempDir()
	proc := filepath.Join(root, "proc")
	sys := filepath.Join(root, "sys")
	if err := os.MkdirAll(proc, 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(proc, "stat"), []byte("cpu 100 0 100 200\ncpu0 100 2 300 400 5 6 7 8 9 10\ncpu1 200 3 400 500 6 7 8 9 10 11\n"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(proc, "meminfo"), []byte("MemTotal: 1024 kB\nMemAvailable: 256 kB\n"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(proc, "uptime"), []byte("120.12 300.00\n"), 0644); err != nil {
		t.Fatal(err)
	}
	zone := filepath.Join(sys, "class/thermal/thermal_zone0")
	if err := os.MkdirAll(zone, 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(zone, "temp"), []byte("46250\n"), 0644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(zone, "type"), []byte("x86_pkg_temp\n"), 0644); err != nil {
		t.Fatal(err)
	}
	r := httptest.NewRecorder()
	hostMetricsHandler(proc, sys, 100).ServeHTTP(r, httptest.NewRequest("GET", "/metrics", nil))
	if r.Code != 200 {
		t.Fatal(r.Code, r.Body.String())
	}
	for _, want := range []string{`node_cpu_seconds_total{cpu="0",mode="user"} 1.000000000`, `node_cpu_seconds_total{cpu="0",mode="steal"} 0.080000000`, `node_cpu_seconds_total{cpu="1",mode="idle"} 5.000000000`, `node_thermalzone_temp_celsius{type="x86_pkg_temp"} 46.250`, `node_memory_MemTotal_bytes 1048576`, `node_memory_MemAvailable_bytes 262144`, `taskforge_node_uptime_seconds 120.12`} {
		if !strings.Contains(r.Body.String(), want) {
			t.Fatalf("missing %s: %s", want, r.Body.String())
		}
	}
	if strings.Contains(r.Body.String(), `mode="guest"`) {
		t.Fatal("guest time must not be double counted")
	}
}
func TestHostMetricsMissingProcIsUnavailable(t *testing.T) {
	r := httptest.NewRecorder()
	hostMetricsHandler(t.TempDir(), t.TempDir(), 100).ServeHTTP(r, httptest.NewRequest("GET", "/metrics", nil))
	if r.Code != 503 {
		t.Fatal(r.Code)
	}
}

func TestHostMetricsRequireBearerToken(t *testing.T) {
	root := t.TempDir()
	proc := filepath.Join(root, "proc")
	if err := os.MkdirAll(proc, 0755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(proc, "stat"), []byte("cpu0 100 2 300 400 5 6 7 8\n"), 0644); err != nil {
		t.Fatal(err)
	}
	tokenPath := filepath.Join(root, "token")
	token := strings.Repeat("a", 64)
	if err := os.WriteFile(tokenPath, []byte(token), 0600); err != nil {
		t.Fatal(err)
	}
	handler := hostMetricsHandlerWithToken(proc, root, 100, tokenPath)
	for _, test := range []struct {
		header string
		status int
	}{{"", 401}, {token, 401}, {"Bearer wrong", 401}, {"Bearer " + token, 200}} {
		r := httptest.NewRecorder()
		req := httptest.NewRequest("GET", "/metrics", nil)
		req.Header.Set("Authorization", test.header)
		handler.ServeHTTP(r, req)
		if r.Code != test.status {
			t.Fatalf("status %d expected %d", r.Code, test.status)
		}
	}
}
