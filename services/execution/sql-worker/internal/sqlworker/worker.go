package sqlworker

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	amqp "github.com/rabbitmq/amqp091-go"
	"log/slog"
	"net"
	"net/http"
	"os"
	"os/exec"
	"slices"
	"sync"
	"sync/atomic"
	"taskforge/sqlworker/internal/compute"
	"time"
)

type QueueClient interface {
	Claim(context.Context, string, string, int, string) (*Job, error)
	Renew(context.Context, string, Job) error
	Complete(context.Context, string, Job, Outcome, time.Duration) error
	Warmup(context.Context, string) ([]Payload, error)
}
type Worker struct {
	Config           Config
	Client           QueueClient
	Registry         *Registry
	Pool             *Pool
	Runner           *JobRunner
	Metrics          *Metrics
	BuildFingerprint string
	namespace        *os.File
	wake             chan struct{}
	slots            chan struct{}
	jobs             sync.WaitGroup
	background       sync.WaitGroup
	brokerReady      atomic.Bool
	suspended        atomic.Bool
	stopping         atomic.Bool
}

func NewWorker(cfg Config) (*Worker, error) {
	client, e := NewInternalClient(cfg.TasksURL, cfg.ExecutionURL, cfg.InternalKey)
	if e != nil {
		return nil, e
	}
	lock, e := lockNamespace(cfg.Cache, cfg.WorkerID)
	if e != nil {
		client.Close()
		return nil, e
	}
	closeResources := func() { lock.Close(); client.Close() }
	identity, e := DetectRuntimeIdentity()
	if e != nil {
		closeResources()
		return nil, e
	}
	sqlite, e := NewSQLiteAdapter(cfg.Cache, cfg.WorkerID, identity.ClientDigests["sqlite"])
	if e != nil {
		closeResources()
		return nil, e
	}
	adapters := []EngineAdapter{sqlite}
	for _, engine := range cfg.Engines {
		a, e := NewServerAdapter(engine, cfg.WorkerID, identity.ClientDigests[engine.Engine])
		if e != nil {
			closeResources()
			return nil, e
		}
		adapters = append(adapters, a)
	}
	metrics := NewMetrics()
	processes, e := NewProcessRunner(metrics)
	if e != nil {
		closeResources()
		return nil, e
	}
	// Run the all-thread policy probe before advertising ANY SQL capability.
	probeCtx, cancel := context.WithTimeout(context.Background(), 8*time.Second)
	cmd := exec.CommandContext(probeCtx, processes.Executable, "self-test-isolation")
	cmd.Env = childEnvironment()
	cmd.Stdout = &cappedBuffer{cap: 1024}
	cmd.Stderr = &cappedBuffer{cap: 8192}
	e = cmd.Run()
	cancel()
	if e != nil {
		closeResources()
		return nil, Unavailable("The mandatory Go all-thread isolation self-test failed.")
	}
	pool := NewPool(cfg.Pool, metrics)
	return &Worker{Config: cfg, Client: client, Registry: NewRegistry(adapters, client, pool, metrics), Pool: pool, Runner: &JobRunner{pool, processes, metrics}, Metrics: metrics, BuildFingerprint: identity.BuildFingerprint, namespace: lock, wake: make(chan struct{}, 1), slots: make(chan struct{}, cfg.Concurrency)}, nil
}
func (w *Worker) signal() {
	select {
	case w.wake <- struct{}{}:
	default:
	}
}
func sleep(ctx context.Context, duration time.Duration) bool {
	timer := time.NewTimer(duration)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}
func (w *Worker) maintain(ctx context.Context) {
	defer w.background.Done()
	warmed := map[string]bool{}
	for ctx.Err() == nil {
		w.Registry.Refresh(ctx)
		targets := w.Registry.Targets()
		w.signal()
		for _, target := range targets {
			if warmed[target] {
				continue
			}
			manifests, e := w.Client.Warmup(ctx, target)
			if e != nil {
				continue
			}
			success := true
			for _, p := range manifests {
				if ctx.Err() != nil {
					return
				}
				a, profile, runtimeProfile, release, e := w.Registry.Acquire(target)
				if e != nil {
					success = false
					break
				}
				if !sameJSON(p.Profile, profile) {
					release()
					success = false
					break
				}
				e = w.Pool.Warm(ctx, a, runtimePoolPayload(p, runtimeProfile))
				release()
				if e != nil {
					success = false
					break
				}
			}
			if success {
				warmed[target] = true
			}
		}
		if !sleep(ctx, 10*time.Second) {
			return
		}
	}
}
func (w *Worker) execute(ctx context.Context, job Job) bool {
	slog.Info("sql_job_started", "job", job.ID, "worker", w.Config.WorkerID, "kind", job.Kind, "engine", job.Payload.Profile.Engine, "target", job.Payload.Profile.Fingerprint)
	defer w.jobs.Done()
	defer w.releaseSlot()
	leaseCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	started := time.Now()
	safetyUntil := time.Now().Add(28 * time.Second)
	if job.LeaseExpiresAt != nil && job.LeaseExpiresAt.Add(-5*time.Second).Before(safetyUntil) {
		safetyUntil = job.LeaseExpiresAt.Add(-5 * time.Second)
	}
	var confirmedUntil atomic.Int64
	confirmedUntil.Store(safetyUntil.UnixNano())
	var watchers sync.WaitGroup
	watchers.Add(2)
	go func() {
		defer watchers.Done()
		tick := time.NewTicker(8 * time.Second)
		defer tick.Stop()
		for {
			select {
			case <-leaseCtx.Done():
				return
			case <-tick.C:
				e := w.Client.Renew(leaseCtx, w.Config.WorkerID, job)
				if errors.Is(e, ErrLostLease) {
					cancel()
					return
				}
				if e == nil {
					confirmedUntil.Store(time.Now().Add(28 * time.Second).UnixNano())
				}
			}
		}
	}()
	go func() {
		defer watchers.Done()
		tick := time.NewTicker(250 * time.Millisecond)
		defer tick.Stop()
		for {
			select {
			case <-leaseCtx.Done():
				return
			case <-tick.C:
				if time.Now().UnixNano() >= confirmedUntil.Load() {
					cancel()
					return
				}
			}
		}
	}()
	defer func() { cancel(); watchers.Wait() }()
	a, profile, runtimeProfile, release, e := w.Registry.Acquire(job.Payload.Profile.Fingerprint)
	out := Outcome{Verdict: "JudgeUnavailable", Result: map[string]any{"error": Unavailable("The exact SQL runtime is no longer available.").PublicError}}
	if e == nil {
		if profile.Fingerprint != runtimeProfile.Fingerprint {
			slog.Info("sql_runtime_alias_selected",
				"job", job.ID,
				"engine", profile.Engine,
				"requested_target", profile.Fingerprint,
				"requested_version", profile.EngineVersion,
				"runtime_target", runtimeProfile.Fingerprint,
				"runtime_version", runtimeProfile.EngineVersion)
		}
		out, e = w.Runner.Run(leaseCtx, job, a, profile, runtimeProfile)
		release()
	}
	if leaseCtx.Err() != nil || errors.Is(e, ErrLostLease) {
		slog.Info("sql_lease_lost", "job", job.ID, "engine", job.Payload.Profile.Engine, "worker", w.Config.WorkerID)
		return false
	}
	if e != nil {
		slog.Warn("sql_job_unacknowledged", "job", job.ID, "error_class", "execution")
		return false
	}
	if value, ok := out.Result["error"]; ok && value != nil {
		raw, _ := json.Marshal(value)
		var problem PublicError
		if DecodeStrict(raw, &problem) == nil && problem.Code == "SQL_CACHE_RECOVERY_REQUIRED" {
			w.Registry.Invalidate(job.Payload.Profile.Fingerprint)
		}
	}
	duration := time.Since(started)
	until := time.Now().Add(45 * time.Second)
	for leaseCtx.Err() == nil {
		e = w.Client.Complete(leaseCtx, w.Config.WorkerID, job, out, duration)
		if e == nil {
			slog.Info("sql_job_completed", "job", job.ID, "worker", w.Config.WorkerID, "engine", job.Payload.Profile.Engine, "materialization", job.Payload.MaterializationKey, "verdict", out.Verdict, "duration_ms", duration.Milliseconds())
			return true
		}
		if errors.Is(e, ErrLostLease) || time.Now().After(until) {
			break
		}
		if !sleep(leaseCtx, time.Second) {
			break
		}
	}
	// A lost completion ACK never re-executes student SQL inside this worker.
	// The API owns terminal state and expired-lease recovery.
	slog.Warn("sql_job_unacknowledged", "job", job.ID, "error_class", "completion-or-lease")
	return false
}
func requiredEnginesReady(statuses []map[string]any) bool {
	ready := map[string]bool{}
	for _, status := range statuses {
		engine, _ := status["engine"].(string)
		profile, _ := status["profile"].(string)
		available, _ := status["ready"].(bool)
		ready[engine] = available && profile != ""
	}
	return ready["sqlite"] && ready["postgresql"] && ready["mysql"]
}
func (w *Worker) HealthHandler() http.Handler {
	return http.HandlerFunc(func(rw http.ResponseWriter, req *http.Request) {
		if req.Method != "GET" {
			rw.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		switch req.URL.Path {
		case "/metrics":
			rw.Header().Set("Content-Type", "text/plain; version=0.0.4")
			_, _ = rw.Write([]byte(w.Metrics.Render()))
		case "/health", "/ready":
			live := !w.stopping.Load()
			statuses := w.Registry.Status()
			ready := len(w.Registry.Targets()) > 0
			if w.Config.RequireAllEngines {
				ready = requiredEnginesReady(statuses)
			}
			ready = ready && w.brokerReady.Load()
			rw.Header().Set("Content-Type", "application/json")
			if !live || (req.URL.Path == "/ready" && !ready) {
				rw.WriteHeader(http.StatusServiceUnavailable)
			}
			_ = json.NewEncoder(rw).Encode(map[string]any{"live": live, "ready": ready, "implementation": ImplementationVersion, "buildFingerprint": w.BuildFingerprint, "engines": statuses, "pool": w.Pool.Stats()})
		default:
			http.NotFound(rw, req)
		}
	})
}
func (w *Worker) Run(parent context.Context) (err error) {
	ctx, cancel := context.WithCancel(parent)
	defer cancel()
	defer w.namespace.Close()
	if client, ok := w.Client.(*InternalClient); ok {
		defer client.Close()
	}
	defer func() {
		w.stopping.Store(true)
		cancel()
		w.jobs.Wait()
		w.background.Wait()
		cleanup, stop := context.WithTimeout(context.Background(), 30*time.Second)
		defer stop()
		if e := w.Pool.Close(cleanup); e != nil {
			slog.Warn("sql_shutdown_cleanup_pending", "error_class", "local-cache")
		}
	}()
	listener, e := net.Listen("tcp", fmt.Sprintf("0.0.0.0:%d", w.Config.HealthPort))
	if e != nil {
		return e
	}
	server := &http.Server{Handler: w.HealthHandler(), ReadHeaderTimeout: 2 * time.Second, ReadTimeout: 5 * time.Second, WriteTimeout: 5 * time.Second, IdleTimeout: 10 * time.Second, MaxHeaderBytes: 4096}
	served := make(chan error, 1)
	go func() { served <- server.Serve(listener) }()
	defer func() {
		stopCtx, stop := context.WithTimeout(context.Background(), 5*time.Second)
		defer stop()
		_ = server.Shutdown(stopCtx)
	}()
	w.background.Add(1)
	go w.maintain(ctx)
	brokerDone := make(chan struct{})
	go func() { defer close(brokerDone); w.consume(ctx) }()
	defer func() { cancel(); <-brokerDone }()
	select {
	case <-ctx.Done():
		return nil
	case e := <-served:
		if !errors.Is(e, http.ErrServerClosed) {
			return e
		}
		return nil
	}
}

func (w *Worker) maySubscribe(ctx context.Context) bool {
	client, ok := w.Client.(*InternalClient)
	if !ok {
		return false
	}
	return client.request(ctx, "execution", http.MethodPost, "/api/internal/execution/worker-access",
		map[string]string{"workload": "sql-worker", "workerId": w.Config.WorkerID}, nil, 5*time.Second) == nil
}

func (w *Worker) releaseSlot() {
	<-w.slots
	if w.suspended.Load() && len(w.slots) == 0 {
		w.signal()
	}
}

func (w *Worker) consume(ctx context.Context) {
	for ctx.Err() == nil {
		if w.suspended.Load() {
			if !sleep(ctx, 5*time.Second) {
				return
			}
			if !w.maySubscribe(ctx) {
				continue
			}
			w.suspended.Store(false)
		}
		targets := w.Registry.Targets()
		if len(targets) == 0 {
			select {
			case <-ctx.Done():
				return
			case <-w.wake:
				continue
			}
		}
		conn, e := compute.Connect(w.Config.Broker)
		if e != nil {
			if !sleep(ctx, 3*time.Second) {
				return
			}
			continue
		}
		session, cancel := context.WithCancel(ctx)
		var wg sync.WaitGroup
		var subscriptions atomic.Int32
		failed := make(chan struct{}, 1)
		closed := conn.NotifyClose(make(chan *amqp.Error, 1))
		for _, target := range targets {
			wg.Add(1)
			go func(target string) {
				defer wg.Done()
				_ = compute.Consume(session, conn, target, w.Config.Concurrency, w.delivery, func() {
					if subscriptions.Add(1) == int32(len(targets)) {
						w.brokerReady.Store(true)
					}
				})
				select {
				case failed <- struct{}{}:
				default:
				}
			}(target)
		}
		// Profile refresh is local runtime health/compatibility, not job polling.
		// Recreate subscriptions only if the set actually changes.
		changed := false
		active := true
		for active {
			select {
			case <-ctx.Done():
				active = false
			case <-closed:
				active = false
			case <-failed:
				active = false
			case <-w.wake:
				if (w.suspended.Load() && len(w.slots) == 0) || !slices.Equal(targets, w.Registry.Targets()) {
					changed = true
					active = false
				}
			}
		}
		cancel()
		w.brokerReady.Store(false)
		_ = conn.Close()
		wg.Wait()
		// No callback can advertise readiness after the session has stopped.
		w.brokerReady.Store(false)
		if !changed && !sleep(ctx, 3*time.Second) {
			return
		}
	}
}

func (w *Worker) delivery(ctx context.Context, target string, message compute.Message) bool {
	select {
	case <-ctx.Done():
		return false
	case w.slots <- struct{}{}:
	}
	if w.suspended.Load() {
		w.releaseSlot()
		return false
	}
	job, e := w.Client.Claim(ctx, w.Config.WorkerID, message.JobID, message.Generation, target)
	if e != nil || job == nil {
		var failure *HTTPFailure
		// SQL readiness requires live subscriptions. During startup only, keep
		// them open if the node is eligible but the readiness probe is pending.
		if errors.As(e, &failure) && (failure.Status == http.StatusServiceUnavailable ||
			(failure.Status == http.StatusConflict && !w.maySubscribe(ctx))) {
			w.suspended.Store(true)
			slog.Warn("sql_worker_suspended", "worker", w.Config.WorkerID, "status", failure.Status)
		}
		w.releaseSlot()
		return e == nil
	}
	w.jobs.Add(1)
	return w.execute(ctx, *job)
}
