package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"net"
	"net/netip"
	"net/url"
	"sort"
	"strings"
	"time"
)

const physicalOwner = "taskforge.io/node"
const workloadLabel = "taskforge.io/workload"

type podTemplate struct {
	Metadata metadata `json:"metadata"`
	Spec     struct {
		NodeSelector map[string]string `json:"nodeSelector"`
		Affinity     struct {
			NodeAffinity struct {
				Required struct {
					Terms []struct {
						Fields []struct {
							Key      string   `json:"key"`
							Operator string   `json:"operator"`
							Values   []string `json:"values"`
						} `json:"matchFields"`
					} `json:"nodeSelectorTerms"`
				} `json:"requiredDuringSchedulingIgnoredDuringExecution"`
			} `json:"nodeAffinity"`
		} `json:"affinity"`
	} `json:"spec"`
}

type kubePod struct {
	Metadata metadata `json:"metadata"`
	Spec     struct {
		NodeName string `json:"nodeName"`
	} `json:"spec"`
	Status struct {
		Phase      string `json:"phase"`
		PodIP      string `json:"podIP"`
		Conditions []struct {
			Type   string `json:"type"`
			Status string `json:"status"`
		} `json:"conditions"`
	} `json:"status"`
}

func ownedWorkloadName(base, node string) string {
	name := base + "--" + node
	if len(name) <= 63 {
		return name
	}
	sum := sha256.Sum256([]byte(node))
	return base + "--" + hex.EncodeToString(sum[:])[:12]
}

func pinnedTo(w workload, nodeName string) bool {
	terms := w.Spec.Template.Spec.Affinity.NodeAffinity.Required.Terms
	return len(terms) == 1 && len(terms[0].Fields) == 1 && terms[0].Fields[0].Key == "metadata.name" &&
		terms[0].Fields[0].Operator == "In" && len(terms[0].Fields[0].Values) == 1 && terms[0].Fields[0].Values[0] == nodeName
}

func podReady(p kubePod) bool {
	if p.Metadata.DeletionTimestamp != nil || p.Status.Phase != "Running" {
		return false
	}
	for _, condition := range p.Status.Conditions {
		if condition.Type == "Ready" {
			return condition.Status == "True"
		}
	}
	return false
}

func podBelongs(p kubePod, w workload, kind string) bool {
	// Generated workloads always have a unique label. Chart StatefulSets are
	// recognized by controller UID, never just a similarly named application.
	if p.Metadata.Labels[workloadLabel] == w.Metadata.Name {
		return true
	}
	for _, owner := range p.Metadata.OwnerReferences {
		if ((kind == "statefulsets" && owner.Kind == "StatefulSet") || (kind == "daemonsets" && owner.Kind == "DaemonSet")) &&
			owner.Name == w.Metadata.Name && owner.UID != "" && owner.UID == w.Metadata.UID {
			return true
		}
	}
	return false
}

func (a *agent) nodePods(ctx context.Context, namespace string) ([]kubePod, error) {
	var list kubeList[kubePod]
	path := "/api/v1/namespaces/" + namespace + "/pods?fieldSelector=" + url.QueryEscape("spec.nodeName="+a.nodeName)
	if err := a.kube.request(ctx, "GET", path, nil, &list); err != nil {
		return nil, err
	}
	if list.Metadata.Continue != "" {
		return nil, errors.New("incomplete local Pod inventory")
	}
	for _, pod := range list.Items {
		if pod.Spec.NodeName != a.nodeName {
			return nil, errors.New("Pod inventory escaped physical node")
		}
	}
	return list.Items, nil
}

func (a *agent) computeBase(w workload, kind string) (string, bool) {
	if kind != "deployments" {
		return "", false
	}
	for base := range computeNames {
		name := ownedWorkloadName(base, a.nodeName)
		if w.Metadata.Name == name && ownedCompute(w, base, a.nodeName) {
			return base, true
		}
	}
	return "", false
}

func (a *agent) observeNode(ctx context.Context) (snapshot, error) {
	n, err := a.localNode(ctx)
	if err != nil {
		return snapshot{}, err
	}
	applied := n.Metadata.Labels[fullAPILabel] == "true"
	s := snapshot{NodeID: a.nodeID, NodeName: a.nodeName, ObservedAt: time.Now().UTC(), Capacity: map[string]string{},
		Allocatable: map[string]string{}, Workloads: []workloadStatus{}, FullAPIDesired: applied, FullAPIApplied: applied}
	a.populateNodeMetadata(ctx, n, &s)
	for _, key := range []string{"cpu", "memory", "ephemeral-storage", "pods"} {
		if value, ok := n.Status.Capacity[key]; ok {
			s.Capacity[key] = value
		}
		if value, ok := n.Status.Allocatable[key]; ok {
			s.Allocatable[key] = value
		}
	}
	for _, condition := range n.Status.Conditions {
		if condition.Type == "Ready" {
			s.NodeReady = condition.Status == "True"
		}
	}
	available := map[string]bool{}
	namespaces := []string{a.namespace}
	if a.dbNamespace != "" {
		namespaces = append(namespaces, a.dbNamespace)
	}
	for _, namespace := range namespaces {
		pods, err := a.nodePods(ctx, namespace)
		if err != nil {
			return snapshot{}, err
		}
		for _, kind := range []string{"deployments", "statefulsets", "daemonsets"} {
			var list kubeList[workload]
			if err = a.kube.request(ctx, "GET", "/apis/apps/v1/namespaces/"+namespace+"/"+kind, nil, &list); err != nil {
				return snapshot{}, err
			}
			if list.Metadata.Continue != "" {
				return snapshot{}, errors.New("incomplete workload inventory")
			}
			for _, w := range list.Items {
				ready, total := 0, 0
				for _, pod := range pods {
					if podBelongs(pod, w, kind) {
						total++
						if podReady(pod) {
							ready++
						}
					}
				}
				expected := pinnedTo(w, a.nodeName)
				if kind == "daemonsets" && len(w.Spec.Template.Spec.NodeSelector) > 0 {
					selected := true
					for key, value := range w.Spec.Template.Spec.NodeSelector {
						if n.Metadata.Labels[key] != value {
							selected = false
						}
					}
					// A per-node DaemonSet must also satisfy physical node affinity when present.
					if len(w.Spec.Template.Spec.Affinity.NodeAffinity.Required.Terms) > 0 {
						selected = selected && pinnedTo(w, a.nodeName)
					}
					expected = selected
				}
				if !expected && total == 0 {
					continue
				}
				desired := total
				if expected {
					desired = 1
					if kind != "daemonsets" && w.Spec.Replicas != nil {
						desired = *w.Spec.Replicas
					}
				}
				current := w.Status.ObservedGeneration >= w.Metadata.Generation
				base, editable := a.computeBase(w, kind)
				s.Workloads = append(s.Workloads, workloadStatus{Name: w.Metadata.Name, Namespace: namespace, Kind: kind,
					ResourceVersion: w.Metadata.ResourceVersion, Desired: desired, Ready: ready, Current: current, Base: base, Editable: editable})
				if namespace == a.namespace && kind == "daemonsets" {
					available[w.Metadata.Name] = expected && current && desired == 1 && ready >= 1
				}
			}
		}
	}
	sort.Slice(s.Workloads, func(i, j int) bool {
		x, y := s.Workloads[i], s.Workloads[j]
		return x.Namespace+"/"+x.Kind+"/"+x.Name < y.Namespace+"/"+y.Kind+"/"+y.Name
	})
	s.FullAPIWorkloadsReady = s.NodeReady && s.FullAPIDesired
	for _, name := range fullAPI {
		if s.FullAPIDesired && !available[name] {
			s.FullAPIWorkloadsReady = false
		}
	}
	return s, nil
}

func actionBase(workloadName string, nodeName string) string {
	for candidate := range computeNames {
		if workloadName == candidate || workloadName == ownedWorkloadName(candidate, nodeName) {
			return candidate
		}
	}
	return ""
}

func (a *agent) controlNode(ctx context.Context, r action) error {
	base := actionBase(r.Workload, a.nodeName)
	if base == "" || r.ExpectedResourceVersion == "" || len(r.ExpectedResourceVersion) > 128 {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if r.Operation != "scale" && r.Operation != "restart" {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if r.Operation == "scale" && (r.Replicas == nil || *r.Replicas < 1 || *r.Replicas > 16) || r.Operation == "restart" && r.Replicas != nil {
		return kubeError{status: 400, method: "control", path: "request", detail: "invalid action"}
	}
	if _, err := a.localNode(ctx); err != nil {
		return err
	}
	name := ownedWorkloadName(base, a.nodeName)
	path := "/apis/apps/v1/namespaces/" + a.namespace + "/deployments/" + name
	var w workload
	if err := a.kube.request(ctx, "GET", path, nil, &w); err != nil {
		return err
	}
	// RBAC is limited to generated names. Recheck placement to reject stale or
	// mislabelled objects even if a manifest was edited outside the controller.
	if !ownedCompute(w, base, a.nodeName) || w.Metadata.ResourceVersion != r.ExpectedResourceVersion {
		return kubeError{status: 409, method: "control", path: path, detail: "ownership, placement or resourceVersion conflict"}
	}
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": r.ExpectedResourceVersion}}
	if r.Operation == "scale" {
		path += "/scale"
		patch["spec"] = map[string]any{"replicas": *r.Replicas}
	} else {
		marker := strings.ReplaceAll(time.Now().UTC().Format("20060102150405.000000000"), ".", "")
		patch["spec"] = map[string]any{"template": map[string]any{"metadata": map[string]any{"annotations": map[string]string{restartRequest: marker, "taskforge.io/restarted-at": time.Now().UTC().Format(time.RFC3339Nano)}}}}
	}
	return a.kube.request(ctx, "PATCH", path, patch, nil)
}

// These URLs come only from the Kubernetes inventory for this physical node,
// never from a browser request or an operator-provided arbitrary target.
func (a *agent) localTrafficProbes(ctx context.Context) ([]string, error) {
	pods, err := a.nodePods(ctx, a.namespace)
	if err != nil {
		return nil, err
	}
	found := map[string]bool{}
	probes := []string{}
	for _, pod := range pods {
		name := pod.Metadata.Labels["app"]
		allowed := false
		for _, required := range fullAPI {
			if name == required {
				allowed = true
				break
			}
		}
		if !allowed || !podReady(pod) {
			continue
		}
		ip, err := netip.ParseAddr(pod.Status.PodIP)
		if err != nil || !ip.IsPrivate() || ip.IsLoopback() || ip.Zone() != "" {
			return nil, errors.New("invalid private Pod address")
		}
		port, path := "8080", "/health/ready"
		if name == "front" {
			port, path = "80", "/health"
		}
		if name == "local-gateway" {
			path = "/health/gateway"
		}
		probes = append(probes, "http://"+net.JoinHostPort(ip.String(), port)+path)
		found[name] = true
	}
	for _, name := range fullAPI {
		if !found[name] {
			return nil, errors.New("local full API probe target missing")
		}
	}
	sort.Strings(probes)
	return probes, nil
}
