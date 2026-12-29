package main

import (
	"context"
	"encoding/hex"
	"errors"
	"fmt"
	"net"
	"net/http"
	"os"
	"os/exec"
	"os/signal"
	"path/filepath"
	"strings"
	"syscall"
	"time"
)

// runHostNode supervises one K3s server (including its embedded etcd) and
// exposes host metrics. The container runtime must be independent of K3s.
func runHostNode() error {
	if os.Geteuid() != 0 {
		return errors.New("host-node requires root and a privileged container")
	}
	config := os.Getenv("K3S_CONFIG_FILE")
	if config == "" {
		config = "/etc/rancher/k3s/config.yaml"
	}
	if !filepath.IsAbs(config) {
		return errors.New("K3S_CONFIG_FILE must be absolute")
	}
	body, err := os.ReadFile(config)
	if err != nil {
		return fmt.Errorf("K3s configuration unavailable: %w", err)
	}
	// This entrypoint promises an embedded-etcd voter. Refuse external stores and
	// dedicated control-plane configurations rather than reporting a false vote.
	if err = validateEmbeddedEtcdConfig(string(body)); err != nil {
		return err
	}
	// K3s merges *.yaml from config.yaml.d; silently accepting an override
	// would allow etcd to be disabled despite the checks above.
	overrides, err := filepath.Glob(config + ".d/*.yaml")
	if err != nil || len(overrides) != 0 {
		return errors.New("K3s configuration overrides must be merged into config.yaml")
	}
	for _, key := range []string{"K3S_DATASTORE_ENDPOINT", "K3S_DISABLE_ETCD"} {
		if os.Getenv(key) != "" {
			return errors.New("host-node requires an embedded-etcd server")
		}
	}
	proc := os.Getenv("TASKFORGE_HOST_PROC")
	if proc == "" {
		proc = "/host/proc"
	}
	sys := os.Getenv("TASKFORGE_HOST_SYS")
	if sys == "" {
		sys = "/host/sys"
	}
	// Fail before launching K3s if host metrics are unavailable or the metrics
	// address is occupied; never leave an unmonitored background K3s process.
	if err = writeHostMetrics(ioDiscard{}, proc, sys, 100); err != nil {
		return fmt.Errorf("host metrics unavailable: %w", err)
	}
	address := os.Getenv("TASKFORGE_METRICS_LISTEN")
	if address == "" {
		address = "127.0.0.1:9100"
	}
	host, port, err := net.SplitHostPort(address)
	if err != nil || net.ParseIP(host) == nil || port != "9100" || (!net.ParseIP(host).IsPrivate() && !net.ParseIP(host).IsLoopback()) {
		return errors.New("metrics listener must be a private or loopback IP on port 9100")
	}
	tokenFile := os.Getenv("TASKFORGE_METRICS_TOKEN_FILE")
	if !net.ParseIP(host).IsLoopback() && (tokenFile == "" || !filepath.IsAbs(tokenFile)) {
		return errors.New("non-loopback metrics require a token file")
	}
	if tokenFile != "" {
		raw, readErr := os.ReadFile(tokenFile)
		token := strings.TrimSpace(string(raw))
		_, hexErr := hex.DecodeString(token)
		if readErr != nil || len(token) != 64 || hexErr != nil || token != strings.ToLower(token) || len(raw) > 256 {
			return errors.New("metrics token is unavailable or invalid")
		}
	}
	listener, err := net.Listen("tcp", address)
	if err != nil {
		return fmt.Errorf("metrics listener: %w", err)
	}
	srv := &http.Server{Handler: hostMetricsHandlerWithToken(proc, sys, 100, tokenFile), ReadHeaderTimeout: 3 * time.Second, ReadTimeout: 5 * time.Second, WriteTimeout: 5 * time.Second, IdleTimeout: 15 * time.Second, MaxHeaderBytes: 8192}
	metricsErr := make(chan error, 1)
	go func() { metricsErr <- srv.Serve(listener) }()
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGTERM, syscall.SIGINT)
	defer stop()
	cmd := exec.Command("/bin/k3s", "server", "--config", config)
	cmd.Stdout = os.Stdout
	cmd.Stderr = os.Stderr
	cmd.Stdin = nil
	if err = cmd.Start(); err != nil {
		_ = srv.Close()
		return fmt.Errorf("start K3s: %w", err)
	}
	// Mark a node only after the actual K3s node is Ready. Observability will
	// continue using the old exporter until this marker appears.
	if name := os.Getenv("TASKFORGE_NODE_NAME"); name != "" {
		if hostname, hostErr := os.Hostname(); hostErr == nil && hostname == name && validID(name) {
			go markHostNodeWhenReady(ctx, name)
		}
	}
	exited := make(chan error, 1)
	go func() { exited <- cmd.Wait() }()
	select {
	case err = <-exited:
		_ = srv.Close()
		if err == nil {
			return errors.New("K3s exited unexpectedly")
		}
		return fmt.Errorf("K3s exited: %w", err)
	case err = <-metricsErr:
		_ = cmd.Process.Signal(syscall.SIGTERM)
		<-exited
		return fmt.Errorf("metrics server stopped: %w", err)
	case <-ctx.Done():
		_ = cmd.Process.Signal(syscall.SIGTERM)
		select {
		case err = <-exited:
		case <-time.After(45 * time.Second):
			_ = cmd.Process.Kill()
			err = <-exited
		}
		shutdown, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = srv.Shutdown(shutdown)
		var exitErr *exec.ExitError
		if errors.As(err, &exitErr) {
			return nil
		}
		return err
	}
}

type ioDiscard struct{}

func (ioDiscard) Write(p []byte) (int, error) { return len(p), nil }

// validateEmbeddedEtcdConfig rejects an external store or a disabled etcd role.
// K3s remains responsible for validating the complete YAML and join token.
func validateEmbeddedEtcdConfig(config string) error {
	isCluster := false
	for _, line := range strings.Split(config, "\n") {
		line = strings.TrimSpace(line)
		if strings.HasPrefix(line, "#") {
			continue
		}
		if strings.HasPrefix(line, "datastore-endpoint:") || strings.HasPrefix(line, "disable-etcd:") {
			return errors.New("host-node requires an embedded-etcd server")
		}
		if strings.HasPrefix(line, "cluster-init:") && strings.TrimSpace(strings.SplitN(line, ":", 2)[1]) == "true" {
			isCluster = true
		}
		if strings.HasPrefix(line, "server:") && strings.Trim(strings.TrimSpace(strings.SplitN(line, ":", 2)[1]), "\"' ") != "" {
			isCluster = true
		}
	}
	if !isCluster {
		return errors.New("K3s config must initialize or join an embedded-etcd cluster")
	}
	return nil
}

// markHostNodeWhenReady uses the local K3s admin kubeconfig, never an externally
// supplied command, and labels only the container's own hostname.
func markHostNodeWhenReady(ctx context.Context, name string) {
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
		attempt, cancel := context.WithTimeout(ctx, 4*time.Second)
		// Wait for this specific node, not merely the Kubernetes API.
		wait := exec.CommandContext(attempt, "/bin/kubectl", "wait", "--for=condition=Ready", "node/"+name, "--timeout=2s")
		err := wait.Run()
		cancel()
		if err != nil {
			continue
		}
		attempt, cancel = context.WithTimeout(ctx, 4*time.Second)
		label := exec.CommandContext(attempt, "/bin/kubectl", "label", "node", name, "taskforge.io/host-node=true", "--overwrite")
		err = label.Run()
		cancel()
		if err == nil {
			return
		}
	}
}
