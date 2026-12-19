package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"regexp"
	"sort"
	"strings"
	"time"
)

var idPattern = regexp.MustCompile(`^[a-z0-9](?:[a-z0-9.-]{0,251}[a-z0-9])?$`)

func validID(s string) bool { return idPattern.MatchString(s) && !strings.Contains(s, "..") }

// Keep this allowlist synchronized with the narrowly scoped RBAC. No generic
// patch, exec, secret access, host mounts or infrastructure scaling endpoint.
var computeNames = map[string]bool{"execution-worker": true, "sql-worker": true, "code-analyzer": true, "image-analyzer": true, "cpp-runner": true, "csharp-runner": true, "java-runner": true, "python-runner": true, "pascal-runner": true, "javascript-runner": true}
var fullAPI = []string{"identity-api", "education-api", "tasks-api", "solutions-api", "execution-api", "ai-api", "support-api", "minecraft-api", "files-api", "notifications-api", "observability-api", "front", "local-gateway"}

type kubeClient struct {
	base   string
	client *http.Client
	token  func() (string, error)
}
type kubeError struct {
	status int
	method string
	path   string
	detail string
}

func (e kubeError) Error() string {
	return fmt.Sprintf("Kubernetes %s %s returned %d: %s", e.method, e.path, e.status, e.detail)
}
func (k *kubeClient) request(ctx context.Context, method, path string, body any, out any) error {
	var reader io.Reader
	if body != nil {
		b, e := json.Marshal(body)
		if e != nil {
			return e
		}
		reader = bytes.NewReader(b)
	}
	req, e := http.NewRequestWithContext(ctx, method, k.base+path, reader)
	if e != nil {
		return errors.New("invalid Kubernetes request")
	}
	token, e := k.token()
	if e != nil || token == "" {
		return errors.New("Kubernetes credential unavailable")
	}
	req.Header.Set("Authorization", "Bearer "+token)
	if body != nil {
		req.Header.Set("Content-Type", "application/merge-patch+json")
	}
	resp, e := k.client.Do(req)
	if e != nil {
		return fmt.Errorf("Kubernetes %s %s unavailable: %w", method, path, e)
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		data, _ := io.ReadAll(io.LimitReader(resp.Body, 64<<10))
		return kubeError{status: resp.StatusCode, method: method, path: path, detail: strings.TrimSpace(string(data))}
	}
	if out == nil {
		return nil
	}
	return json.NewDecoder(io.LimitReader(resp.Body, 16<<20)).Decode(out)
}

type metadata struct {
	Name              string            `json:"name"`
	ResourceVersion   string            `json:"resourceVersion"`
	Generation        int64             `json:"generation"`
	UID               string            `json:"uid"`
	Labels            map[string]string `json:"labels"`
	Annotations       map[string]string `json:"annotations"`
	DeletionTimestamp *time.Time        `json:"deletionTimestamp,omitempty"`
	OwnerReferences   []struct {
		Kind string `json:"kind"`
		Name string `json:"name"`
		UID  string `json:"uid"`
	} `json:"ownerReferences,omitempty"`
}
type node struct {
	Metadata metadata `json:"metadata"`
	Status   struct {
		Capacity    map[string]string `json:"capacity"`
		Allocatable map[string]string `json:"allocatable"`
		Conditions  []struct {
			Type   string `json:"type"`
			Status string `json:"status"`
		} `json:"conditions"`
		Addresses []struct {
			Type    string `json:"type"`
			Address string `json:"address"`
		} `json:"addresses"`
		NodeInfo struct {
			KubeletVersion string `json:"kubeletVersion"`
			KernelVersion  string `json:"kernelVersion"`
			OSImage        string `json:"osImage"`
		} `json:"nodeInfo"`
	} `json:"status"`
}
type kubeList[T any] struct {
	Metadata struct {
		Continue string `json:"continue"`
	} `json:"metadata"`
	Items []T `json:"items"`
}
type workload struct {
	Metadata metadata `json:"metadata"`
	Spec     struct {
		Replicas *int        `json:"replicas"`
		Template podTemplate `json:"template"`
	} `json:"spec"`
	Status struct {
		ReadyReplicas      int   `json:"readyReplicas"`
		AvailableReplicas  int   `json:"availableReplicas"`
		ObservedGeneration int64 `json:"observedGeneration"`
	} `json:"status"`
}
type workloadStatus struct {
	Name            string `json:"name"`
	Namespace       string `json:"namespace"`
	Kind            string `json:"kind"`
	ResourceVersion string `json:"resourceVersion"`
	Desired         int    `json:"desired"`
	Ready           int    `json:"ready"`
	Current         bool   `json:"current"`
	Base            string `json:"base,omitempty"`
	Editable        bool   `json:"editable"`
}
type snapshot struct {
	NodeID                string            `json:"nodeId"`
	NodeName              string            `json:"nodeName"`
	ObservedAt            time.Time         `json:"observedAt"`
	NodeReady             bool              `json:"nodeReady"`
	FullAPIWorkloadsReady bool              `json:"fullApiWorkloadsReady"`
	FullAPIDesired        bool              `json:"fullApiDesired"`
	FullAPIApplied        bool              `json:"fullApiApplied"`
	Capacity              map[string]string `json:"capacity"`
	Allocatable           map[string]string `json:"allocatable"`
	Workloads             []workloadStatus  `json:"workloads"`
	Host                  hostReport        `json:"host"`
	Network               networkReport     `json:"network"`
}
type agent struct {
	nodeID, nodeName, namespace, dbNamespace string
	kube                                     *kubeClient
	singleCluster                            bool
}

func (a *agent) localNode(ctx context.Context) (node, error) {
	if a.singleCluster {
		var n node
		if err := a.kube.request(ctx, "GET", "/api/v1/nodes/"+a.nodeName, nil, &n); err != nil {
			return node{}, err
		}
		if n.Metadata.Name != a.nodeName {
			return node{}, errors.New("node identity mismatch")
		}
		return n, nil
	}
	// Compatibility for the isolated RF1 development profile only. Its
	// unsuffixed Deployments are not node-scoped. The main single-cluster
	// profile uses the explicit physical-node contract above.
	var list kubeList[node]
	e := a.kube.request(ctx, "GET", "/api/v1/nodes", nil, &list)
	if e != nil {
		return node{}, e
	}
	if list.Metadata.Continue != "" || len(list.Items) != 1 || list.Items[0].Metadata.Name != a.nodeName {
		return node{}, errors.New("not an independent single-node site")
	}
	return list.Items[0], nil
}
func (a *agent) observe(ctx context.Context) (snapshot, error) {
	if a.singleCluster {
		return a.observeNode(ctx)
	}
	n, e := a.localNode(ctx)
	if e != nil {
		return snapshot{}, e
	}
	s := snapshot{NodeID: a.nodeID, NodeName: a.nodeName, ObservedAt: time.Now().UTC(), Capacity: map[string]string{}, Allocatable: map[string]string{}, Workloads: []workloadStatus{}, FullAPIDesired: true, FullAPIApplied: true}
	a.populateNodeMetadata(ctx, n, &s)
	for _, key := range []string{"cpu", "memory", "ephemeral-storage", "pods"} {
		if v, ok := n.Status.Capacity[key]; ok {
			s.Capacity[key] = v
		}
		if v, ok := n.Status.Allocatable[key]; ok {
			s.Allocatable[key] = v
		}
	}
	for _, c := range n.Status.Conditions {
		if c.Type == "Ready" {
			s.NodeReady = c.Status == "True"
		}
	}
	available := map[string]bool{}
	namespaces := []string{a.namespace}
	if a.dbNamespace != "" {
		namespaces = append(namespaces, a.dbNamespace)
	}
	for _, ns := range namespaces {
		for _, kind := range []string{"deployments", "statefulsets"} {
			var list kubeList[workload]
			if e = a.kube.request(ctx, "GET", "/apis/apps/v1/namespaces/"+ns+"/"+kind, nil, &list); e != nil {
				return snapshot{}, e
			}
			if list.Metadata.Continue != "" {
				return snapshot{}, errors.New("incomplete workload inventory")
			}
			for _, w := range list.Items {
				desired := 1
				if w.Spec.Replicas != nil {
					desired = *w.Spec.Replicas
				}
				current := w.Status.ObservedGeneration >= w.Metadata.Generation
				ready := w.Status.ReadyReplicas
				if kind == "deployments" && w.Status.AvailableReplicas < ready {
					ready = w.Status.AvailableReplicas
				}
				_, editable := computeNames[w.Metadata.Name]
				s.Workloads = append(s.Workloads, workloadStatus{Name: w.Metadata.Name, Namespace: ns, Kind: kind,
					ResourceVersion: w.Metadata.ResourceVersion, Desired: desired, Ready: ready, Current: current,
					Base: w.Metadata.Name, Editable: editable})
				if ns == a.namespace && kind == "deployments" {
					available[w.Metadata.Name] = current && desired > 0 && ready >= desired
				}
			}
		}
	}
	sort.Slice(s.Workloads, func(i, j int) bool {
		x, y := s.Workloads[i], s.Workloads[j]
		return x.Namespace+"/"+x.Kind+"/"+x.Name < y.Namespace+"/"+y.Kind+"/"+y.Name
	})
	s.FullAPIWorkloadsReady = s.NodeReady
	for _, name := range fullAPI {
		if !available[name] {
			s.FullAPIWorkloadsReady = false
		}
	}
	// This is workload readiness, NOT traffic readiness for DNS decisions.
	return s, nil
}

type action struct {
	Operation               string `json:"operation"`
	Workload                string `json:"workload"`
	ExpectedResourceVersion string `json:"expectedResourceVersion"`
	Replicas                *int   `json:"replicas,omitempty"`
}

func (a *agent) control(ctx context.Context, r action) error {
	if a.singleCluster {
		return a.controlNode(ctx, r)
	}
	if !computeNames[r.Workload] || r.ExpectedResourceVersion == "" || len(r.ExpectedResourceVersion) > 128 {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if r.Operation != "scale" && r.Operation != "restart" {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if r.Operation == "scale" && (r.Replicas == nil || *r.Replicas < 1 || *r.Replicas > 16) || r.Operation == "restart" && r.Replicas != nil {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if _, e := a.localNode(ctx); e != nil {
		return e
	}
	path := "/apis/apps/v1/namespaces/" + a.namespace + "/deployments/" + r.Workload
	// A resourceVersion precondition makes operator actions compare-and-swap.
	// A restart is not a drain; the operator must explicitly accept interruption.
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": r.ExpectedResourceVersion}}
	if r.Operation == "scale" {
		path += "/scale"
		patch["spec"] = map[string]any{"replicas": *r.Replicas}
	} else {
		patch["spec"] = map[string]any{"template": map[string]any{"metadata": map[string]any{"annotations": map[string]string{"taskforge.io/restarted-at": time.Now().UTC().Format(time.RFC3339Nano)}}}}
	}
	return a.kube.request(ctx, "PATCH", path, patch, nil)
}
func (a *agent) handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /health", func(w http.ResponseWriter, r *http.Request) { w.WriteHeader(200) })
	mux.HandleFunc("GET /ready", func(w http.ResponseWriter, r *http.Request) {
		if _, e := a.localNode(r.Context()); e != nil {
			http.Error(w, "Kubernetes unavailable", 503)
			return
		}
		w.WriteHeader(200)
	})
	mux.HandleFunc("GET /status", func(w http.ResponseWriter, r *http.Request) {
		s, e := a.observe(r.Context())
		if e != nil {
			http.Error(w, "inventory unavailable", 503)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(s)
	})
	mux.HandleFunc("POST /control", func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Content-Type") != "application/json" {
			http.Error(w, "JSON required", 415)
			return
		}
		var cmd action
		if decodeStrict(http.MaxBytesReader(w, r.Body, 4096), &cmd) != nil {
			http.Error(w, "invalid action", 400)
			return
		}
		if e := a.control(r.Context(), cmd); e != nil {
			var ke kubeError
			status := 503
			if errors.As(e, &ke) && (ke.status == 400 || ke.status == 404 || ke.status == 409) {
				status = ke.status
			}
			log.Printf("control rejected node=%s operation=%s workload=%s status=%d error=%v", a.nodeID, cmd.Operation, cmd.Workload, status, e)
			http.Error(w, "control rejected", status)
			return
		}
		log.Printf("control accepted node=%s operation=%s workload=%s", a.nodeID, cmd.Operation, cmd.Workload)
		w.WriteHeader(202)
	})
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Cache-Control", "no-store")
		host, _, e := net.SplitHostPort(r.Host)
		if e != nil {
			host = r.Host
		}
		remote, _, e := net.SplitHostPort(r.RemoteAddr)
		// Access is limited to the pod loopback (kubectl exec or authenticated
		// Kubernetes port-forward). No public Service or browser-origin requests.
		if e != nil || net.ParseIP(remote) == nil || !net.ParseIP(remote).IsLoopback() || (host != "localhost" && host != "127.0.0.1" && host != "::1") || r.Header.Get("Origin") != "" || r.Header.Get("Sec-Fetch-Site") != "" {
			http.Error(w, "forbidden", 403)
			return
		}
		mux.ServeHTTP(w, r)
	})
}
