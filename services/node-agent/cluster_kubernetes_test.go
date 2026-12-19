package main

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"testing"
)

func nodeResponse() string {
	return `{"metadata":{"name":"machine-a","labels":{"taskforge.io/member":"true","taskforge.io/full-api":"true","taskforge.io/compute":"true"}},"status":{"capacity":{"cpu":"4"},"conditions":[{"type":"Ready","status":"True"}]}}`
}
func nodeWorkload(base, owner string) map[string]any {
	name := ownedWorkloadName(base, owner)
	field := map[string]any{"key": "metadata.name", "operator": "In", "values": []string{owner}}
	term := map[string]any{"matchFields": []any{field}}
	required := map[string]any{"nodeSelectorTerms": []any{term}}
	affinity := map[string]any{"nodeAffinity": map[string]any{"requiredDuringSchedulingIgnoredDuringExecution": required}}
	template := map[string]any{
		"metadata": map[string]any{"labels": map[string]string{"app": base, physicalOwner: owner, workloadLabel: name}},
		"spec":     map[string]any{"nodeSelector": map[string]string{"taskforge.io/member": "true"}, "affinity": affinity},
	}
	return map[string]any{
		"metadata": map[string]any{"name": name, "resourceVersion": "7", "generation": 2, "labels": map[string]string{physicalOwner: owner}},
		"spec":     map[string]any{"replicas": 2, "template": template},
		"status":   map[string]any{"readyReplicas": 2, "availableReplicas": 2, "observedGeneration": 2},
	}
}
func TestUnifiedClusterAllowsOwnComputeAndFencesOtherNodes(t *testing.T) {
	patches := 0
	misplaced := false
	foreignAffinity := false
	a, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/api/v1/nodes/machine-a" {
			io.WriteString(w, nodeResponse())
			return
		}
		expected := "/apis/apps/v1/namespaces/app/deployments/sql-worker--machine-a"
		if r.URL.Path == expected && r.Method == "GET" {
			own := nodeWorkload("sql-worker", "machine-a")
			if misplaced {
				own["metadata"].(map[string]any)["labels"] = map[string]string{physicalOwner: "machine-b"}
			}
			if foreignAffinity {
				ownTemplate := own["spec"].(map[string]any)["template"].(map[string]any)
				otherTemplate := nodeWorkload("sql-worker", "machine-b")["spec"].(map[string]any)["template"].(map[string]any)
				ownTemplate["spec"] = otherTemplate["spec"]
			}
			json.NewEncoder(w).Encode(own)
			return
		}
		if r.Method == "PATCH" && r.URL.Path == expected+"/scale" {
			patches++
			data, _ := io.ReadAll(r.Body)
			if !strings.Contains(string(data), `"resourceVersion":"7"`) || !strings.Contains(string(data), `"replicas":3`) {
				t.Errorf("wrong CAS patch: %s", data)
			}
			w.WriteHeader(200)
			return
		}
		t.Errorf("unexpected Kubernetes access: %s %s", r.Method, r.URL.Path)
		w.WriteHeader(403)
	})
	a.singleCluster = true
	headers := map[string]string{"Content-Type": "application/json"}
	body := `{"operation":"scale","workload":"sql-worker--machine-a","expectedResourceVersion":"7","replicas":3}`
	status, _ := request(t, s, "POST", "/control", body, headers)
	if status != 202 || patches != 1 {
		t.Fatalf("own node action rejected: %d / %d", status, patches)
	}
	status, _ = request(t, s, "POST", "/control", strings.ReplaceAll(body, "machine-a", "machine-b"), headers)
	if status != 400 || patches != 1 {
		t.Fatal("another physical node allowed")
	}
	status, _ = request(t, s, "POST", "/control", strings.ReplaceAll(body, `"7"`, `"6"`), headers)
	if status != 409 || patches != 1 {
		t.Fatal("stale inventory allowed")
	}
	misplaced = true
	status, _ = request(t, s, "POST", "/control", body, headers)
	if status != 409 || patches != 1 {
		t.Fatal("changed placement allowed")
	}
	misplaced = false
	foreignAffinity = true
	status, _ = request(t, s, "POST", "/control", body, headers)
	if status != 409 || patches != 1 {
		t.Fatal("labels concealed foreign physical affinity")
	}
}
func daemonResponse() []map[string]any {
	items := []map[string]any{}
	for _, name := range fullAPI {
		items = append(items, map[string]any{"metadata": map[string]any{"name": name, "generation": 2, "resourceVersion": "8"},
			"spec":   map[string]any{"template": map[string]any{"spec": map[string]any{"nodeSelector": map[string]string{"taskforge.io/member": "true", "taskforge.io/full-api": "true"}}}},
			"status": map[string]any{"desiredNumberScheduled": 3, "numberReady": 3, "observedGeneration": 2}})
	}
	return items
}
func localPodResponse(exclude string, foreign bool) []map[string]any {
	items := []map[string]any{}
	for _, name := range fullAPI {
		if name == exclude {
			continue
		}
		node := "machine-a"
		if foreign {
			node = "machine-b"
		}
		items = append(items, map[string]any{"metadata": map[string]any{"name": name + "-local", "labels": map[string]string{"app": name, workloadLabel: name}},
			"spec": map[string]any{"nodeName": node}, "status": map[string]any{"phase": "Running", "podIP": "10.52.0.5", "conditions": []any{map[string]any{"type": "Ready", "status": "True"}}}})
	}
	return items
}
func TestUnifiedClusterReportsLocalPodsInsteadOfGlobalReadyCounts(t *testing.T) {
	exclude := ""
	foreign := false
	a, s := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/api/v1/nodes/machine-a":
			io.WriteString(w, nodeResponse())
		case "/api/v1/namespaces/app/pods":
			if r.URL.Query().Get("fieldSelector") != "spec.nodeName=machine-a" {
				t.Error("not scoped to local node")
			}
			json.NewEncoder(w).Encode(map[string]any{"items": localPodResponse(exclude, foreign)})
		case "/apis/apps/v1/namespaces/app/daemonsets":
			json.NewEncoder(w).Encode(map[string]any{"items": daemonResponse()})
		default:
			io.WriteString(w, `{"items":[]}`)
		}
	})
	a.singleCluster = true
	status, data := request(t, s, "GET", "/status", "", nil)
	var got snapshot
	json.Unmarshal(data, &got)
	if status != 200 || !got.FullAPIWorkloadsReady || len(got.Workloads) != len(fullAPI) {
		t.Fatalf("valid local full API rejected: %d %s", status, data)
	}
	for _, w := range got.Workloads {
		if w.Desired != 1 || w.Ready != 1 {
			t.Fatal("cluster-wide counts leaked into local state")
		}
	}
	exclude = "identity-api"
	status, data = request(t, s, "GET", "/status", "", nil)
	json.Unmarshal(data, &got)
	if status != 200 || got.FullAPIWorkloadsReady {
		t.Fatal("healthy remote replicas hid missing local identity")
	}
	exclude = ""
	foreign = true
	status, _ = request(t, s, "GET", "/status", "", nil)
	if status != 503 {
		t.Fatal("foreign Pod list accepted")
	}
}
func TestUnifiedTrafficChecksUsePhysicalPodAddresses(t *testing.T) {
	a, _ := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/api/v1/namespaces/app/pods" {
			t.Errorf("unexpected read %s", r.URL.Path)
		}
		json.NewEncoder(w).Encode(map[string]any{"items": localPodResponse("", false)})
	})
	a.singleCluster = true
	probes, err := a.localTrafficProbes(context.Background())
	if err != nil || len(probes) != len(fullAPI) {
		t.Fatalf("probe set: %v", err)
	}
	for _, probe := range probes {
		if !strings.HasPrefix(probe, "http://10.52.0.5:") {
			t.Fatalf("not a local Pod: %s", probe)
		}
	}
}
func TestPerNodeNameIsBoundedAndDeterministic(t *testing.T) {
	node := strings.Repeat("a", 63)
	name := ownedWorkloadName("javascript-runner", node)
	if len(name) > 63 || name == ownedWorkloadName("javascript-runner", strings.Repeat("b", 63)) {
		t.Fatal("invalid bounded node identity")
	}
}
