package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestEtcdPolicyFollowsServerNodesAndPreservesOtherEgress(t *testing.T) {
	var patch map[string]any
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch {
		case strings.HasPrefix(r.URL.Path, "/api/v1/nodes"):
			_, _ = w.Write([]byte(`{"items":[{"metadata":{"labels":{"node-role.kubernetes.io/etcd":"true"}},"status":{"addresses":[{"type":"InternalIP","address":"10.80.0.7"}]}},{"metadata":{"labels":{}},"status":{"addresses":[{"type":"InternalIP","address":"10.80.0.8"}]}}]}`))
		case r.Method == http.MethodGet:
			_, _ = w.Write([]byte(`{"metadata":{"resourceVersion":"5"},"spec":{"podSelector":{"matchLabels":{"app":"node-exporter"}},"egress":[{"to":[{"ipBlock":{"cidr":"10.80.0.1/32"}}],"ports":[{"protocol":"TCP","port":2379}]},{"ports":[{"protocol":"UDP","port":53}]}]}}`))
		case r.Method == http.MethodPatch:
			if err := json.NewDecoder(r.Body).Decode(&patch); err != nil {
				t.Error(err)
			}
		default:
			http.Error(w, "unexpected", http.StatusBadRequest)
		}
	}))
	defer server.Close()
	client := &kubeClient{base: server.URL, client: server.Client(), token: func() (string, error) { return "token", nil }}
	if err := reconcileEtcdPolicy(context.Background(), client, "taskforge-v2"); err != nil {
		t.Fatal(err)
	}
	raw, err := json.Marshal(patch)
	if err != nil {
		t.Fatal(err)
	}
	got := string(raw)
	if !strings.Contains(got, `"resourceVersion":"5"`) || !strings.Contains(got, `10.80.0.7/32`) || !strings.Contains(got, `"port":53`) || strings.Contains(got, `10.80.0.1/32`) || strings.Contains(got, `10.80.0.8/32`) {
		t.Fatalf("unexpected policy patch: %s", got)
	}
}
