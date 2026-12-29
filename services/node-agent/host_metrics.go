package main

import (
	"bufio"
	"context"
	"crypto/subtle"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"math"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"syscall"
	"time"
)

var metricSafeLabel = regexp.MustCompile(`^[a-zA-Z0-9_.-]{1,96}$`)

// writeHostMetrics reads live host counters at scrape time. No sampler runs in
// the background; CPU usage is calculated from counter deltas by observability.
func writeHostMetrics(w io.Writer, procRoot, sysRoot string, ticks float64) error {
	if ticks <= 0 {
		return fmt.Errorf("invalid clock ticks")
	}
	f, err := os.Open(filepath.Join(procRoot, "stat"))
	if err != nil {
		return err
	}
	defer f.Close()
	modes := []string{"user", "nice", "system", "idle", "iowait", "irq", "softirq", "steal"}
	scanner := bufio.NewScanner(io.LimitReader(f, 4<<20))
	count := 0
	for scanner.Scan() {
		fields := strings.Fields(scanner.Text())
		if len(fields) == 0 || !strings.HasPrefix(fields[0], "cpu") || fields[0] == "cpu" {
			continue
		}
		cpu := strings.TrimPrefix(fields[0], "cpu")
		if cpu == "" {
			continue
		}
		if _, e := strconv.ParseUint(cpu, 10, 32); e != nil {
			continue
		}
		if len(fields) < 5 {
			return fmt.Errorf("invalid cpu counters")
		}
		for i, mode := range modes {
			if i+1 >= len(fields) {
				break
			}
			n, e := strconv.ParseUint(fields[i+1], 10, 64)
			if e != nil {
				return fmt.Errorf("invalid cpu counter")
			}
			if _, e = fmt.Fprintf(w, "node_cpu_seconds_total{cpu=\"%s\",mode=\"%s\"} %.9f\n", cpu, mode, float64(n)/ticks); e != nil {
				return e
			}
		}
		count++
	}
	if err := scanner.Err(); err != nil {
		return err
	}
	if count == 0 {
		return fmt.Errorf("no cpu counters")
	}
	if b, e := os.ReadFile(filepath.Join(procRoot, "meminfo")); e == nil {
		allowed := map[string]bool{"MemTotal": true, "MemAvailable": true, "MemFree": true, "SwapTotal": true, "SwapFree": true}
		for _, line := range strings.Split(string(b), "\n") {
			f := strings.Fields(line)
			if len(f) != 3 || f[2] != "kB" {
				continue
			}
			name := strings.TrimSuffix(f[0], ":")
			if !allowed[name] {
				continue
			}
			value, e := strconv.ParseUint(f[1], 10, 54)
			if e != nil {
				continue
			}
			fmt.Fprintf(w, "node_memory_%s_bytes %d\n", name, value*1024)
		}
	}
	if b, e := os.ReadFile(filepath.Join(procRoot, "uptime")); e == nil {
		if f := strings.Fields(string(b)); len(f) > 0 {
			if n, e := strconv.ParseFloat(f[0], 64); e == nil && !math.IsNaN(n) && !math.IsInf(n, 0) && n >= 0 {
				fmt.Fprintf(w, "taskforge_node_uptime_seconds %.2f\n", n)
			}
		}
	}
	// The host root must be explicitly mounted; absent mount means no disk sample.
	root := os.Getenv("TASKFORGE_HOST_ROOT")
	if root == "" {
		root = "/host/root"
	}
	var disk syscall.Statfs_t
	if e := syscall.Statfs(root, &disk); e == nil && disk.Bsize > 0 {
		fmt.Fprintf(w, "node_filesystem_size_bytes{mountpoint=\"/\"} %d\n", disk.Blocks*uint64(disk.Bsize))
		fmt.Fprintf(w, "node_filesystem_avail_bytes{mountpoint=\"/\"} %d\n", disk.Bavail*uint64(disk.Bsize))
		fmt.Fprintf(w, "node_filesystem_free_bytes{mountpoint=\"/\"} %d\n", disk.Bfree*uint64(disk.Bsize))
	}
	paths, _ := filepath.Glob(filepath.Join(sysRoot, "class/thermal/thermal_zone*/temp"))
	for _, path := range paths {
		b, e := os.ReadFile(path)
		if e != nil {
			continue
		}
		n, e := strconv.ParseFloat(strings.TrimSpace(string(b)), 64)
		if e != nil || math.IsNaN(n) || math.IsInf(n, 0) || n < -100000 || n > 200000 {
			continue
		}
		label, _ := os.ReadFile(filepath.Join(filepath.Dir(path), "type"))
		kind := strings.TrimSpace(string(label))
		if !metricSafeLabel.MatchString(kind) {
			kind = filepath.Base(filepath.Dir(path))
		}
		fmt.Fprintf(w, "node_thermalzone_temp_celsius{type=\"%s\"} %.3f\n", kind, n/1000)
	}
	paths, _ = filepath.Glob(filepath.Join(sysRoot, "class/hwmon/hwmon*/temp*_input"))
	for _, path := range paths {
		b, e := os.ReadFile(path)
		if e != nil {
			continue
		}
		n, e := strconv.ParseFloat(strings.TrimSpace(string(b)), 64)
		if e != nil || math.IsNaN(n) || math.IsInf(n, 0) || n < -100000 || n > 200000 {
			continue
		}
		stem := strings.TrimSuffix(filepath.Base(path), "_input")
		label, _ := os.ReadFile(filepath.Join(filepath.Dir(path), stem+"_label"))
		kind := strings.TrimSpace(string(label))
		if !metricSafeLabel.MatchString(kind) {
			kind = stem
		}
		chip := filepath.Base(filepath.Dir(path))
		fmt.Fprintf(w, "node_hwmon_temp_celsius{chip=\"%s\",sensor=\"%s\",label=\"%s\"} %.3f\n", chip, stem, kind, n/1000)
	}
	return nil
}

func hostMetricsHandler(procRoot, sysRoot string, ticks float64) http.Handler {
	return hostMetricsHandlerWithToken(procRoot, sysRoot, ticks, "")
}

func hostMetricsHandlerWithToken(procRoot, sysRoot string, ticks float64, tokenFile string) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /metrics", func(w http.ResponseWriter, r *http.Request) {
		if tokenFile != "" {
			token, err := os.ReadFile(tokenFile)
			if err != nil || len(token) > 256 {
				http.Error(w, "metrics unavailable", http.StatusServiceUnavailable)
				return
			}
			expected := strings.TrimSpace(string(token))
			header := r.Header.Get("Authorization")
			given := strings.TrimPrefix(header, "Bearer ")
			if !strings.HasPrefix(header, "Bearer ") || len(expected) < 32 || subtle.ConstantTimeCompare([]byte(expected), []byte(given)) != 1 {
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
		}
		// Buffer before writing so failed scrapes return an error rather than a partial 200.
		var b strings.Builder
		if err := writeHostMetrics(&b, procRoot, sysRoot, ticks); err != nil {
			http.Error(w, "host metrics unavailable", http.StatusServiceUnavailable)
			return
		}
		w.Header().Set("Content-Type", "text/plain; version=0.0.4; charset=utf-8")
		_, _ = io.WriteString(w, b.String())
	})
	mux.HandleFunc("GET /health", func(w http.ResponseWriter, _ *http.Request) { w.WriteHeader(http.StatusOK) })
	return mux
}
func runHostMetrics() error {
	proc := os.Getenv("TASKFORGE_HOST_PROC")
	if proc == "" {
		proc = "/host/proc"
	}
	sys := os.Getenv("TASKFORGE_HOST_SYS")
	if sys == "" {
		sys = "/host/sys"
	}
	if err := writeHostMetrics(io.Discard, proc, sys, 100); err != nil {
		return fmt.Errorf("host metrics unavailable: %w", err)
	}
	log.Print("node agent host metrics listening on :9100")
	mux := http.NewServeMux()
	mux.Handle("/", hostMetricsHandler(proc, sys, 100))
	// This endpoint is opt-in. The token must be provisioned separately from
	// application secrets and the etcd credential must only be mounted here.
	if tokenPath := os.Getenv("TASKFORGE_ETCD_CONTROL_TOKEN_FILE"); tokenPath != "" {
		if !filepath.IsAbs(tokenPath) {
			return errors.New("etcd control token path must be absolute")
		}
		go runEtcdPolicyReconciler()
		authorized := func(r *http.Request) bool {
			token, err := os.ReadFile(tokenPath)
			expected := strings.TrimSpace(string(token))
			header := r.Header.Get("Authorization")
			given := strings.TrimPrefix(header, "Bearer ")
			return err == nil && len(token) <= 256 && len(expected) >= 32 && strings.HasPrefix(header, "Bearer ") && subtle.ConstantTimeCompare([]byte(expected), []byte(given)) == 1
		}
		mux.HandleFunc("GET /etcd/status", func(w http.ResponseWriter, r *http.Request) {
			if !authorized(r) {
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			ctx, cancel := context.WithTimeout(r.Context(), 20*time.Second)
			defer cancel()
			status, err := inspectEtcd(ctx, os.Getenv("TASKFORGE_ETCD_ENDPOINT"))
			if err != nil {
				log.Printf("etcd status unavailable: %v", err)
				http.Error(w, "etcd status unavailable", http.StatusServiceUnavailable)
				return
			}
			if lease, leaseErr := newOperationLeaseClient(); leaseErr == nil {
				leaseState, _, readErr := lease.request(ctx, http.MethodGet, nil)
				lease.client.CloseIdleConnections()
				if readErr == nil {
					status.ControlAvailable = true
					status.OperationLocked = leaseState.Spec.HolderIdentity != ""
				}
			}
			w.Header().Set("Content-Type", "application/json")
			w.Header().Set("Cache-Control", "no-store")
			_ = json.NewEncoder(w).Encode(status)
		})
		mux.HandleFunc("POST /etcd/transfer", func(w http.ResponseWriter, r *http.Request) {
			if !authorized(r) {
				http.Error(w, "unauthorized", http.StatusUnauthorized)
				return
			}
			var input struct {
				Target string `json:"target"`
			}
			r.Body = http.MaxBytesReader(w, r.Body, 4096)
			if err := decodeStrict(r.Body, &input); err != nil || !validID(input.Target) {
				http.Error(w, "invalid target", http.StatusBadRequest)
				return
			}
			ctx, cancel := context.WithTimeout(r.Context(), 43*time.Second)
			defer cancel()
			status, err := guardedEtcdTransfer(ctx, os.Getenv("TASKFORGE_ETCD_ENDPOINT"), input.Target)
			if err != nil {
				log.Printf("etcd transfer unavailable: %v", err)
				http.Error(w, "etcd transfer failed or could not be verified", http.StatusConflict)
				return
			}
			w.Header().Set("Content-Type", "application/json")
			w.Header().Set("Cache-Control", "no-store")
			_ = json.NewEncoder(w).Encode(status)
		})
	}
	s := &http.Server{Addr: ":9100", Handler: mux, ReadHeaderTimeout: 3 * time.Second, ReadTimeout: 5 * time.Second, WriteTimeout: 45 * time.Second, IdleTimeout: 15 * time.Second, MaxHeaderBytes: 8192}
	return s.ListenAndServe()
}
