package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net/netip"
	"net/url"
	"os"
	"sort"
	"strings"
	"time"
)

type policyDestination struct {
	IPBlock *struct {
		CIDR   string   `json:"cidr"`
		Except []string `json:"except"`
	} `json:"ipBlock"`
}
type policyPort struct {
	Protocol string `json:"protocol"`
	Port     int    `json:"port"`
	EndPort  *int   `json:"endPort"`
}
type policyRule struct {
	To    []policyDestination `json:"to"`
	Ports []policyPort        `json:"ports"`
}
type nodeAgentPolicy struct {
	Metadata metadata `json:"metadata"`
	Spec     struct {
		PodSelector struct {
			MatchLabels map[string]string `json:"matchLabels"`
		} `json:"podSelector"`
		Egress []json.RawMessage `json:"egress"`
	} `json:"spec"`
}

// reconcileEtcdPolicy updates only the agent's explicitly named NetworkPolicy.
// A complete node inventory and a resourceVersion precondition are required.
func reconcileEtcdPolicy(ctx context.Context, k *kubeClient, namespace string) error {
	if !validID(namespace) || strings.Contains(namespace, ".") {
		return errors.New("invalid agent namespace")
	}
	ips := map[string]bool{}
	next := ""
	seen := map[string]bool{}
	for {
		path := "/api/v1/nodes?limit=500"
		if next != "" {
			path += "&continue=" + url.QueryEscape(next)
		}
		var page kubeList[node]
		if err := k.request(ctx, "GET", path, nil, &page); err != nil {
			return err
		}
		for _, n := range page.Items {
			if _, ok := n.Metadata.Labels["node-role.kubernetes.io/etcd"]; !ok {
				continue
			}
			var address string
			for _, a := range n.Status.Addresses {
				if a.Type == "InternalIP" {
					address = a.Address
					break
				}
			}
			ip, err := netip.ParseAddr(address)
			if err != nil || !ip.Is4() || !ip.IsPrivate() {
				return errors.New("invalid etcd node address")
			}
			ips[ip.String()+"/32"] = true
		}
		next = page.Metadata.Continue
		if next == "" {
			break
		}
		if seen[next] {
			return errors.New("repeated Kubernetes inventory cursor")
		}
		seen[next] = true
	}
	if len(ips) == 0 {
		return errors.New("empty etcd node inventory")
	}
	path := "/apis/networking.k8s.io/v1/namespaces/" + url.PathEscape(namespace) + "/networkpolicies/node-exporter-isolation"
	var policy nodeAgentPolicy
	if err := k.request(ctx, "GET", path, nil, &policy); err != nil {
		return err
	}
	if policy.Metadata.ResourceVersion == "" || policy.Spec.PodSelector.MatchLabels["app"] != "node-exporter" {
		return errors.New("invalid agent network policy")
	}
	previous := map[string]bool{}
	preserved := make([]json.RawMessage, 0, len(policy.Spec.Egress))
	for _, raw := range policy.Spec.Egress {
		var rule policyRule
		if err := json.Unmarshal(raw, &rule); err != nil {
			return errors.New("invalid agent egress rule")
		}
		etcd := false
		for _, p := range rule.Ports {
			if p.Port == 2379 {
				etcd = true
			}
		}
		if !etcd {
			preserved = append(preserved, raw)
			continue
		}
		if len(rule.Ports) != 1 || rule.Ports[0].Protocol != "TCP" || rule.Ports[0].EndPort != nil || len(rule.To) != 1 || rule.To[0].IPBlock == nil || len(rule.To[0].IPBlock.Except) != 0 {
			return errors.New("unexpected etcd egress rule")
		}
		prefix, err := netip.ParsePrefix(rule.To[0].IPBlock.CIDR)
		if err != nil || !prefix.Addr().Is4() || !prefix.Addr().IsPrivate() || prefix.Bits() != 32 {
			return errors.New("invalid etcd egress destination")
		}
		previous[prefix.String()] = true
	}
	equal := len(previous) == len(ips)
	if equal {
		for ip := range ips {
			if !previous[ip] {
				equal = false
				break
			}
		}
	}
	if equal {
		return nil
	}
	addresses := make([]string, 0, len(ips))
	for ip := range ips {
		addresses = append(addresses, ip)
	}
	sort.Strings(addresses)
	egress := make([]any, 0, len(addresses)+len(preserved))
	for _, ip := range addresses {
		egress = append(egress, map[string]any{"to": []any{map[string]any{"ipBlock": map[string]any{"cidr": ip}}}, "ports": []any{map[string]any{"protocol": "TCP", "port": 2379}}})
	}
	for _, raw := range preserved {
		egress = append(egress, raw)
	}
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": policy.Metadata.ResourceVersion}, "spec": map[string]any{"egress": egress}}
	if err := k.request(ctx, "PATCH", path, patch, nil); err != nil {
		return fmt.Errorf("update agent network policy: %w", err)
	}
	return nil
}

func runEtcdPolicyReconciler() {
	namespace := os.Getenv("TASKFORGE_CONTROL_NAMESPACE")
	lease, err := newOperationLeaseClient()
	if err != nil {
		log.Printf("node network policy unavailable: %v", err)
		return
	}
	defer lease.client.CloseIdleConnections()
	k := &kubeClient{base: "https://kubernetes.default.svc", client: lease.client, token: func() (string, error) { b, e := os.ReadFile(lease.tokenFile); return strings.TrimSpace(string(b)), e }}
	ticker := time.NewTicker(60 * time.Second)
	defer ticker.Stop()
	for {
		ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		err = reconcileEtcdPolicy(ctx, k, namespace)
		cancel()
		var apiErr kubeError
		if err != nil && !(errors.As(err, &apiErr) && apiErr.status == 409) {
			log.Printf("node network policy reconcile failed: %v", err)
		}
		<-ticker.C
	}
}
