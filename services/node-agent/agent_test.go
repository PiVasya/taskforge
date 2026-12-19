package main

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func testAgent(t *testing.T, kube http.HandlerFunc) (*agent, *httptest.Server) {
	t.Helper()
	s := httptest.NewServer(kube)
	t.Cleanup(s.Close)
	a := &agent{nodeID: "site-a", nodeName: "machine-a", namespace: "app", dbNamespace: "db", kube: &kubeClient{base: s.URL, client: s.Client(), token: func() (string, error) { return "test-token", nil }}}
	server := httptest.NewServer(a.handler())
	t.Cleanup(server.Close)
	return a, server
}

const oneNode = `{"items":[{"metadata":{"name":"machine-a"},"status":{"capacity":{"cpu":"4","memory":"8Gi"},"conditions":[{"type":"Ready","status":"True"}]}}]}`

func request(t *testing.T, s *httptest.Server, method, path, body string, headers map[string]string) (int, []byte) {
	t.Helper()
	r, e := http.NewRequest(method, s.URL+path, strings.NewReader(body))
	if e != nil {
		t.Fatal(e)
	}
	for k, v := range headers {
		r.Header.Set(k, v)
	}
	resp, e := s.Client().Do(r)
	if e != nil {
		t.Fatal(e)
	}
	defer resp.Body.Close()
	b, e := io.ReadAll(resp.Body)
	if e != nil {
		t.Fatal(e)
	}
	return resp.StatusCode, b
}
func TestObserveWholeNodeAndRedact(t *testing.T) {
	_, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer test-token" {
			t.Error("missing credential")
		}
		if r.URL.Path == "/api/v1/nodes" {
			io.WriteString(w, oneNode)
			return
		}
		if r.URL.Path == "/apis/apps/v1/namespaces/app/deployments" {
			items := []map[string]any{}
			for _, name := range fullAPI {
				items = append(items, map[string]any{"metadata": map[string]any{"name": name, "generation": 2, "resourceVersion": "5"}, "spec": map[string]any{"replicas": 1, "template": map[string]any{"secret": "do-not-return"}}, "status": map[string]any{"readyReplicas": 1, "availableReplicas": 1, "observedGeneration": 2}})
			}
			json.NewEncoder(w).Encode(map[string]any{"items": items})
			return
		}
		if r.URL.Path == "/apis/apps/v1/namespaces/db/statefulsets" {
			io.WriteString(w, `{"items":[{"metadata":{"name":"yb-tserver","generation":1},"spec":{"replicas":1},"status":{"readyReplicas":1,"observedGeneration":1}}]}`)
			return
		}
		io.WriteString(w, `{"items":[]}`)
	})
	status, b := request(t, s, "GET", "/status", "", nil)
	if status != 200 {
		t.Fatalf("status %d: %s", status, b)
	}
	var got snapshot
	if e := json.Unmarshal(b, &got); e != nil {
		t.Fatal(e)
	}
	if got.NodeID != "site-a" || !got.FullAPIWorkloadsReady || len(got.Workloads) != len(fullAPI)+1 || strings.Contains(string(b), "do-not-return") {
		t.Fatalf("bad snapshot %s", b)
	}
}
func TestLocalControlCASAndAllowlist(t *testing.T) {
	var patches int
	_, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/api/v1/nodes" {
			io.WriteString(w, oneNode)
			return
		}
		patches++
		if r.Method != "PATCH" || r.URL.Path != "/apis/apps/v1/namespaces/app/deployments/sql-worker/scale" || r.Header.Get("Content-Type") != "application/merge-patch+json" {
			t.Errorf("unexpected Kubernetes request %s %s", r.Method, r.URL.Path)
		}
		var p struct {
			Metadata struct{ ResourceVersion string }
			Spec     struct{ Replicas int }
		}
		json.NewDecoder(r.Body).Decode(&p)
		if p.Metadata.ResourceVersion != "7" || p.Spec.Replicas != 4 {
			t.Errorf("unexpected patch %+v", p)
		}
		w.WriteHeader(409)
	})
	h := map[string]string{"Content-Type": "application/json"}
	for _, body := range []string{`{"operation":"scale","workload":"rabbitmq","expectedResourceVersion":"7","replicas":4}`, `{"operation":"scale","workload":"sql-worker","expectedResourceVersion":"7","replicas":0}`, `{"operation":"scale","workload":"sql-worker","replicas":4}`, `{"operation":"shell","workload":"sql-worker","expectedResourceVersion":"7"}`, `{"operation":"restart","workload":"sql-worker","expectedResourceVersion":"7","extra":"evil"}`} {
		status, _ := request(t, s, "POST", "/control", body, h)
		if status != 400 {
			t.Fatalf("unsafe action status %d", status)
		}
	}
	body := `{"operation":"scale","workload":"sql-worker","expectedResourceVersion":"7","replicas":4}`
	status, _ := request(t, s, "POST", "/control", body, map[string]string{"Content-Type": "application/json", "Origin": "https://evil.example"})
	if status != 403 || patches != 0 {
		t.Fatal("browser request accepted")
	}
	status, _ = request(t, s, "POST", "/control", body, h)
	if status != 409 || patches != 1 {
		t.Fatalf("conflict not preserved: %d %d", status, patches)
	}
}
func TestRestartAndMultiNodeFence(t *testing.T) {
	multi := false
	patches := 0
	_, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/api/v1/nodes" {
			if multi {
				io.WriteString(w, `{"items":[{"metadata":{"name":"machine-a"}},{"metadata":{"name":"machine-b"}}]}`)
			} else {
				io.WriteString(w, oneNode)
			}
			return
		}
		patches++
		if r.URL.Path != "/apis/apps/v1/namespaces/app/deployments/cpp-runner" {
			t.Errorf("unexpected path %s", r.URL.Path)
		}
		b, _ := io.ReadAll(r.Body)
		if !strings.Contains(string(b), `"resourceVersion":"7"`) || !strings.Contains(string(b), "taskforge.io/restarted-at") {
			t.Errorf("invalid restart patch %s", b)
		}
		w.WriteHeader(200)
	})
	h := map[string]string{"Content-Type": "application/json"}
	body := `{"operation":"restart","workload":"cpp-runner","expectedResourceVersion":"7"}`
	status, _ := request(t, s, "POST", "/control", body, h)
	if status != 202 || patches != 1 {
		t.Fatal("restart not accepted")
	}
	multi = true
	status, _ = request(t, s, "POST", "/control", body, h)
	if status != 503 || patches != 1 {
		t.Fatal("multi-node site allowed mutation")
	}
}

func TestComputeOnlySiteDoesNotNeedLocalDatabaseOrAPI(t *testing.T) {
	a, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/v1/nodes":
			io.WriteString(w, oneNode)
		case "/apis/apps/v1/namespaces/app/deployments":
			io.WriteString(w, `{"items":[{"metadata":{"name":"sql-worker","generation":1},"spec":{"replicas":2},"status":{"readyReplicas":2,"availableReplicas":2,"observedGeneration":1}}]}`)
		case "/apis/apps/v1/namespaces/app/statefulsets":
			io.WriteString(w, `{"items":[]}`)
		default:
			t.Errorf("unexpected request for compute-only site: %s", r.URL.Path)
			w.WriteHeader(403)
		}
	})
	a.dbNamespace = ""
	status, b := request(t, s, "GET", "/status", "", nil)
	if status != 200 {
		t.Fatalf("status %d", status)
	}
	var got snapshot
	if err := json.Unmarshal(b, &got); err != nil {
		t.Fatal(err)
	}
	if got.FullAPIWorkloadsReady || len(got.Workloads) != 1 || got.Workloads[0].Ready != 2 {
		t.Fatalf("bad compute-only snapshot: %s", b)
	}
}

func TestRuntimeErrorsExcludeRawMessagesAndResponseBodies(t *testing.T) {
	const privateDetail = "Host=db;Password=secret;path=/private/source"
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusForbidden)
		_, _ = io.WriteString(w, privateDetail)
	}))
	defer s.Close()
	client := kubeClient{base: s.URL, client: s.Client(), token: func() (string, error) { return "test-token", nil }}
	err := client.request(context.Background(), http.MethodGet, "/private/path", nil, nil)
	if err == nil {
		t.Fatal("expected Kubernetes status error")
	}
	if got := boundedError(err); got != "kubernetes_status_403" {
		t.Fatalf("unexpected error metadata %q", got)
	}
	if text := err.Error(); strings.Contains(text, "secret") || strings.Contains(text, "/private/") {
		t.Fatalf("raw Kubernetes diagnostics exposed: %q", text)
	}
	if text := boundedError(errors.New(privateDetail)); strings.Contains(text, "secret") || strings.Contains(text, "Host=") || strings.Contains(text, "/private/") {
		t.Fatalf("raw external error exposed: %q", text)
	}
}

func TestControlErrorsExcludeEndpointsAndResponseBodies(t *testing.T) {
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusServiceUnavailable)
		_, _ = io.WriteString(w, "Password=secret")
	}))
	defer s.Close()
	client := clusterClient{urls: []string{s.URL}, nodeID: "node-a", client: s.Client(),
		token: func() (string, error) { return strings.Repeat("a", 64), nil }}
	err := client.request(context.Background(), http.MethodGet, "/control", nil, nil)
	if err == nil {
		t.Fatal("expected control request failure")
	}
	text := boundedError(err)
	if text != "all private control endpoints unavailable: status=503 readError=false" {
		t.Fatalf("unexpected control metadata %q", text)
	}
	if strings.Contains(text, "secret") || strings.Contains(text, s.URL) {
		t.Fatalf("raw control diagnostics exposed: %q", text)
	}
}

func TestHostCollectorErrorsExposeOnlySafeCodes(t *testing.T) {
	got := hostCollectorErrors([]string{"ufw_status_exit_1", "ufw status exited 1: Password=secret", "/private/path"})
	want := "ufw_status_exit_1; host_collector_error_hidden; host_collector_error_hidden"
	if got != want {
		t.Fatalf("unexpected collector diagnostics %q", got)
	}
	if strings.Contains(got, "secret") || strings.Contains(got, "/private/") {
		t.Fatalf("raw collector diagnostics exposed: %q", got)
	}
}
