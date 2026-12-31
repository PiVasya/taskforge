package main

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"sync/atomic"
	"testing"
)

func desiredWorkloads() map[string]map[string]any {
	result := map[string]map[string]any{}
	for base := range computeNames {
		workload := nodeWorkload(base, "machine-a")
		workload["spec"].(map[string]any)["replicas"] = defaultComputeReplicas(base)
		result[base] = workload
	}
	return result
}

func desiredWorkloadAtPath(workloads map[string]map[string]any, path string) (string, map[string]any) {
	for base, workload := range workloads {
		if strings.HasSuffix(path, "/deployments/"+ownedWorkloadName(base, "machine-a")) {
			return base, workload
		}
	}
	return "", nil
}

func TestDesiredRestartMarkerAndReplicasConvergeOnce(t *testing.T) {
	marker := strings.Repeat("a", 32)
	workloads := desiredWorkloads()
	var patches atomic.Int64
	a, _ := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodGet && r.URL.Path == "/api/v1/nodes/machine-a" {
			_, _ = io.WriteString(w, nodeResponse())
			return
		}
		base, workload := desiredWorkloadAtPath(workloads, r.URL.Path)
		if workload == nil {
			t.Errorf("unexpected request: %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusForbidden)
			return
		}
		if r.Method == http.MethodGet {
			_ = json.NewEncoder(w).Encode(workload)
			return
		}
		if r.Method != http.MethodPatch {
			t.Errorf("unexpected method: %s", r.Method)
			w.WriteHeader(http.StatusForbidden)
			return
		}
		patches.Add(1)
		var patch struct {
			Metadata struct {
				ResourceVersion string `json:"resourceVersion"`
			} `json:"metadata"`
			Spec struct {
				Replicas *int `json:"replicas"`
				Template struct {
					Metadata struct {
						Annotations map[string]string `json:"annotations"`
					} `json:"metadata"`
				} `json:"template"`
			} `json:"spec"`
		}
		if err := json.NewDecoder(r.Body).Decode(&patch); err != nil {
			t.Error(err)
		}
		if base != "sql-worker" || patch.Metadata.ResourceVersion != "7" || patch.Spec.Replicas == nil || *patch.Spec.Replicas != 4 ||
			patch.Spec.Template.Metadata.Annotations[restartRequest] != marker {
			t.Errorf("unexpected desired patch for %s: %+v", base, patch)
		}
		workload["spec"].(map[string]any)["replicas"] = 4
		workload["spec"].(map[string]any)["template"].(map[string]any)["metadata"].(map[string]any)["annotations"] = map[string]string{restartRequest: marker}
		_, _ = io.WriteString(w, `{}`)
	})
	a.singleCluster = true
	view := controlView{Generation: 9, LocalFullAPI: true, LocalCompute: true, LocalEnabled: true,
		ComputeReplicas: map[string]int{"sql-worker": 4}, ComputeRestarts: map[string]string{"sql-worker": marker}}
	for range 2 {
		generation, err := a.applyDesired(context.Background(), view)
		if err != nil || generation != 9 {
			t.Fatalf("applyDesired() generation=%d error=%v", generation, err)
		}
	}
	if patches.Load() != 1 {
		t.Fatalf("restart marker caused %d patches, want exactly one", patches.Load())
	}
}

func TestDrainingComputeScalesToZeroAndRestoresConfiguredReplicas(t *testing.T) {
	workloads := desiredWorkloads()
	workloads["sql-worker"]["spec"].(map[string]any)["replicas"] = 4
	var replicas []int
	computeEnabled := true
	nodeJSON := func() string {
		if computeEnabled {
			return nodeResponse()
		}
		labels := strings.Replace(nodeResponse(), `"taskforge.io/compute":"true"`, `"taskforge.io/compute":"false"`, 1)
		return strings.Replace(labels, `"taskforge.io/full-api":"true"`, `"taskforge.io/full-api":"false"`, 1)
	}
	a, _ := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodGet && r.URL.Path == "/api/v1/nodes/machine-a" {
			_, _ = io.WriteString(w, nodeJSON())
			return
		}
		base, workload := desiredWorkloadAtPath(workloads, r.URL.Path)
		if r.Method == http.MethodPatch && r.URL.Path == "/api/v1/nodes/machine-a" {
			computeEnabled = !computeEnabled
			_, _ = io.WriteString(w, nodeJSON())
			return
		}
		if workload == nil {
			t.Errorf("unexpected request: %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusForbidden)
			return
		}
		if r.Method == http.MethodGet {
			_ = json.NewEncoder(w).Encode(workload)
			return
		}
		var patch struct {
			Spec struct {
				Replicas *int `json:"replicas"`
			} `json:"spec"`
		}
		_ = json.NewDecoder(r.Body).Decode(&patch)
		if patch.Spec.Replicas != nil {
			if base == "sql-worker" {
				replicas = append(replicas, *patch.Spec.Replicas)
			}
			workload["spec"].(map[string]any)["replicas"] = *patch.Spec.Replicas
		}
		_, _ = io.WriteString(w, `{}`)
	})
	a.singleCluster = true
	view := controlView{Generation: 10, LocalFullAPI: true, LocalCompute: true, LocalEnabled: true, LocalDraining: true,
		ComputeReplicas: map[string]int{"sql-worker": 4}}
	if _, err := a.applyDesired(context.Background(), view); err != nil {
		t.Fatal(err)
	}
	view.Generation, view.LocalDraining = 11, false
	if _, err := a.applyDesired(context.Background(), view); err != nil {
		t.Fatal(err)
	}
	if len(replicas) != 2 || replicas[0] != 0 || replicas[1] != 4 {
		t.Fatalf("replica transitions = %v, want [0 4]", replicas)
	}
}

func TestCPUQuantityValidation(t *testing.T) {
	if got := cpuCountFromQuantity("2500m"); got == nil || *got != 3 {
		t.Fatalf("2500m CPU count = %v", got)
	}
	if got := cpuCountFromQuantity("bad"); got != nil {
		t.Fatal("invalid CPU quantity accepted")
	}
}

func TestRemovedComputeRoleScalesExistingWorkerAndIgnoresMissingInventory(t *testing.T) {
	workload := nodeWorkload("sql-worker", "machine-a")
	patches := 0
	inactiveNode := strings.ReplaceAll(nodeResponse(), `":"true"`, `":"false"`)
	a, _ := testAgent(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/api/v1/nodes/machine-a" {
			_, _ = io.WriteString(w, inactiveNode)
			return
		}
		base, _ := desiredWorkloadAtPath(map[string]map[string]any{"sql-worker": workload}, r.URL.Path)
		if base != "sql-worker" {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		if r.Method == http.MethodGet {
			_ = json.NewEncoder(w).Encode(workload)
			return
		}
		var patch struct {
			Spec struct {
				Replicas *int `json:"replicas"`
			} `json:"spec"`
		}
		_ = json.NewDecoder(r.Body).Decode(&patch)
		if patch.Spec.Replicas == nil || *patch.Spec.Replicas != 0 {
			t.Errorf("removed compute role patch = %+v", patch)
		}
		patches++
		_, _ = io.WriteString(w, `{}`)
	})
	a.singleCluster = true
	generation, err := a.applyDesired(context.Background(), controlView{Generation: 12, LocalEnabled: true})
	if err != nil || generation != 12 || patches != 1 {
		t.Fatalf("generation=%d patches=%d error=%v", generation, patches, err)
	}
}

func TestDesiredAcceptsDisabledWorkload(t *testing.T) {
	view := controlView{Generation: 1, ComputeReplicas: map[string]int{"image-analyzer": 0}}
	if err := validateDesired(view); err != nil {
		t.Fatalf("disabled workload rejected: %v", err)
	}
	view.ComputeReplicas["image-analyzer"] = -1
	if err := validateDesired(view); err == nil {
		t.Fatal("negative replicas accepted")
	}
}
