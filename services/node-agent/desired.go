package main

import (
	"context"
	"errors"
	"fmt"
	"sort"
	"strings"
)

const (
	fullAPILabel   = "taskforge.io/full-api"
	computeLabel   = "taskforge.io/compute"
	restartRequest = "taskforge.io/restart-request"
)

func effectiveFullAPI(view controlView) bool {
	return view.LocalFullAPI && view.LocalEnabled && !view.LocalDraining
}

func effectiveCompute(view controlView) bool {
	return view.LocalCompute && view.LocalEnabled && !view.LocalDraining
}

func defaultComputeReplicas(base string) int {
	switch base {
	case "cpp-runner", "csharp-runner", "java-runner", "python-runner", "pascal-runner":
		return 2
	default:
		return 1
	}
}

func validRestartMarker(value string) bool {
	if len(value) != 32 {
		return false
	}
	for _, r := range value {
		if !strings.ContainsRune("0123456789abcdef", r) {
			return false
		}
	}
	return true
}

func validateDesired(view controlView) error {
	if view.Generation < 1 || len(view.ComputeReplicas) > len(computeNames) || len(view.ComputeRestarts) > len(computeNames) {
		return errors.New("invalid desired-state generation or map size")
	}
	for base, replicas := range view.ComputeReplicas {
		if !computeNames[base] || replicas < 1 || replicas > 16 {
			return fmt.Errorf("invalid desired replicas for %s", base)
		}
	}
	for base, marker := range view.ComputeRestarts {
		if !computeNames[base] || !validRestartMarker(marker) {
			return fmt.Errorf("invalid desired restart marker for %s", base)
		}
	}
	return nil
}

// applyDesired changes only this agent's Node labels and its own allowlisted
// compute Deployments. The persisted restart annotation is the convergence
// marker: once observed, the same operator request never restarts Pods again.
func (a *agent) applyDesired(ctx context.Context, view controlView) (int64, error) {
	if !a.singleCluster {
		// The independent RF1 profile has no central node-label lifecycle. Keep
		// its existing loopback /control endpoint for explicit operator actions.
		return view.Generation, validateDesired(view)
	}
	if err := validateDesired(view); err != nil {
		return 0, err
	}
	n, err := a.localNode(ctx)
	if err != nil {
		return 0, fmt.Errorf("read own Node before reconcile: %w", err)
	}
	fullAPI, compute := effectiveFullAPI(view), effectiveCompute(view)
	labels := map[string]string{}
	if (n.Metadata.Labels[fullAPILabel] == "true") != fullAPI {
		labels[fullAPILabel] = map[bool]string{true: "true", false: "false"}[fullAPI]
	}
	if (n.Metadata.Labels[computeLabel] == "true") != compute {
		labels[computeLabel] = map[bool]string{true: "true", false: "false"}[compute]
	}
	if len(labels) > 0 {
		patch := map[string]any{"metadata": map[string]any{"resourceVersion": n.Metadata.ResourceVersion, "labels": labels}}
		var updated node
		if err = a.kube.request(ctx, "PATCH", "/api/v1/nodes/"+a.nodeName, patch, &updated); err != nil {
			return 0, fmt.Errorf("apply own Node lifecycle labels: %w", err)
		}
		if updated.Metadata.Name != a.nodeName || (updated.Metadata.Labels[fullAPILabel] == "true") != fullAPI || (updated.Metadata.Labels[computeLabel] == "true") != compute {
			return 0, fmt.Errorf("own Node lifecycle patch was not confirmed: fullApi desired=%t actual=%q compute desired=%t actual=%q", fullAPI, updated.Metadata.Labels[fullAPILabel], compute, updated.Metadata.Labels[computeLabel])
		}
	}
	bases := make([]string, 0, len(computeNames))
	for base := range computeNames {
		bases = append(bases, base)
	}
	sort.Strings(bases)
	for _, base := range bases {
		if err = a.reconcileCompute(ctx, view, base, compute); err != nil {
			return 0, fmt.Errorf("reconcile %s: %w", base, err)
		}
	}
	return view.Generation, nil
}

func ownedCompute(w workload, base, nodeName string) bool {
	name := ownedWorkloadName(base, nodeName)
	return w.Metadata.Name == name && w.Metadata.Labels[physicalOwner] == nodeName &&
		w.Spec.Template.Metadata.Labels[physicalOwner] == nodeName &&
		w.Spec.Template.Metadata.Labels["app"] == base && pinnedTo(w, nodeName)
}

func (a *agent) reconcileCompute(ctx context.Context, view controlView, base string, enabled bool) error {
	name := ownedWorkloadName(base, a.nodeName)
	path := "/apis/apps/v1/namespaces/" + a.namespace + "/deployments/" + name
	var w workload
	if err := a.kube.request(ctx, "GET", path, nil, &w); err != nil {
		var kubernetesError kubeError
		// Removing the Compute role must scale pre-existing workers to zero. A
		// node which never had that role has no Deployments and nothing to patch.
		if !view.LocalCompute && errors.As(err, &kubernetesError) && kubernetesError.status == 404 {
			return nil
		}
		return err
	}
	if !ownedCompute(w, base, a.nodeName) {
		return kubeError{status: 409, method: "reconcile", path: path, detail: "workload ownership or physical placement mismatch"}
	}
	desired := 0
	if enabled {
		desired = defaultComputeReplicas(base)
		if value, ok := view.ComputeReplicas[base]; ok {
			desired = value
		}
	}
	current := 1
	if w.Spec.Replicas != nil {
		current = *w.Spec.Replicas
	}
	marker := view.ComputeRestarts[base]
	restartNeeded := marker != "" && w.Spec.Template.Metadata.Annotations[restartRequest] != marker
	if current == desired && !restartNeeded {
		return nil
	}
	spec := map[string]any{}
	if current != desired {
		spec["replicas"] = desired
	}
	if restartNeeded {
		spec["template"] = map[string]any{"metadata": map[string]any{"annotations": map[string]string{restartRequest: marker}}}
	}
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": w.Metadata.ResourceVersion}, "spec": spec}
	return a.kube.request(ctx, "PATCH", path, patch, nil)
}
