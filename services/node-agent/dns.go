package main

import (
	"errors"
	"net/netip"
	"sort"
	"strings"
)

// Offline dry-run only. These observations must eventually be obtained from
// the authoritative cluster registry and independent direct readiness probes.
// This code never receives a Cloudflare token or issues any DNS mutation.
type dnsInput struct {
	LocalNodeID      string            `json:"localNodeId"`
	ControllerNodeID string            `json:"controllerNodeId"`
	Revision         int64             `json:"revision"`
	Mode             string            `json:"mode"`
	Hostname         string            `json:"hostname"`
	Nodes            []dnsNode         `json:"nodes"`
	Records          []dnsRecord       `json:"records"`
	OwnedRecordIDs   map[string]string `json:"ownedRecordIds"`
}
type dnsNode struct {
	ID       string `json:"id"`
	OriginIP string `json:"originIp"`
	FullAPI  bool   `json:"fullApi"`
	Enabled  bool   `json:"enabled"`
	Draining bool   `json:"draining"`
	Health   string `json:"health"`
}
type dnsRecord struct {
	ID      string `json:"id"`
	Name    string `json:"name"`
	Type    string `json:"type"`
	Content string `json:"content"`
	Proxied bool   `json:"proxied"`
}
type dnsChange struct {
	NodeID   string `json:"nodeId"`
	RecordID string `json:"recordId,omitempty"`
	IP       string `json:"ip"`
}
type dnsPlan struct {
	Revision            int64       `json:"revision"`
	Add                 []dnsChange `json:"add"`
	RemoveAfterReadback []dnsChange `json:"removeAfterReadback"`
	Blocked             string      `json:"blocked,omitempty"`
}

func ipv4(s string) bool {
	a, e := netip.ParseAddr(s)
	return e == nil && a.Is4() && !a.IsUnspecified() && !a.IsLoopback() && !a.IsMulticast()
}
func planDNS(in dnsInput) (dnsPlan, error) {
	p := dnsPlan{Revision: in.Revision, Add: []dnsChange{}, RemoveAfterReadback: []dnsChange{}}
	if in.Mode != "Off" && in.Mode != "DryRun" {
		return p, errors.New("only Off and DryRun are supported")
	}
	if in.Mode == "Off" {
		p.Blocked = "dns_off"
		return p, nil
	}
	if !validID(in.LocalNodeID) || !validID(in.ControllerNodeID) || in.Revision < 1 || !validID(in.Hostname) || !strings.Contains(in.Hostname, ".") {
		return p, errors.New("invalid DNS control configuration")
	}
	if in.LocalNodeID != in.ControllerNodeID {
		p.Blocked = "not_controller"
		return p, nil
	}
	nodes := map[string]dnsNode{}
	ips := map[string]bool{}
	for _, n := range in.Nodes {
		if !validID(n.ID) || nodes[n.ID].ID != "" {
			return p, errors.New("invalid or duplicate node")
		}
		if n.Health != "Healthy" && n.Health != "Unhealthy" && n.Health != "Unknown" && n.Health != "Degraded" {
			return p, errors.New("invalid health")
		}
		if n.FullAPI {
			if !ipv4(n.OriginIP) || ips[n.OriginIP] {
				return p, errors.New("invalid or duplicate origin IP")
			}
			ips[n.OriginIP] = true
		}
		nodes[n.ID] = n
	}
	if _, ok := nodes[in.ControllerNodeID]; !ok {
		return p, errors.New("controller not in inventory")
	}
	owned := map[string][]dnsRecord{}
	seen := map[string]bool{}
	foreignIPs := map[string]bool{}
	existingIPs := map[string]bool{}
	for _, r := range in.Records {
		if r.ID == "" || seen[r.ID] {
			return p, errors.New("invalid or duplicate DNS record ID")
		}
		seen[r.ID] = true
		nodeID, isOwned := in.OwnedRecordIDs[r.ID]
		if isOwned {
			if _, ok := nodes[nodeID]; !ok || r.Name != in.Hostname || r.Type != "A" || !r.Proxied || !ipv4(r.Content) {
				return p, errors.New("owned record outside managed boundary")
			}
			owned[nodeID] = append(owned[nodeID], r)
			existingIPs[r.Content] = true
		} else if r.Name == in.Hostname && r.Type == "A" {
			foreignIPs[r.Content] = true
		}
	}
	survivors := 0
	for _, n := range in.Nodes {
		eligible := n.FullAPI && n.Enabled && !n.Draining
		healthy := eligible && n.Health == "Healthy"
		retainUnknown := eligible && (n.Health == "Unknown" || n.Health == "Degraded")
		kept := false
		for _, r := range owned[n.ID] {
			if retainUnknown || healthy && r.Content == n.OriginIP && !kept {
				survivors++
				kept = true
				continue
			}
			p.RemoveAfterReadback = append(p.RemoveAfterReadback, dnsChange{n.ID, r.ID, r.Content})
		}
		if healthy && !kept {
			if foreignIPs[n.OriginIP] || existingIPs[n.OriginIP] {
				return dnsPlan{}, errors.New("origin conflicts with existing record; explicit adoption required")
			}
			p.Add = append(p.Add, dnsChange{NodeID: n.ID, IP: n.OriginIP})
		}
	}
	// A removal plan must not leave the managed origin set empty. Even when
	// adds exist, callers must confirm them via readback BEFORE any removal.
	if survivors+len(p.Add) == 0 && len(p.RemoveAfterReadback) > 0 {
		p.RemoveAfterReadback = []dnsChange{}
		p.Blocked = "last_origin_fence"
	}
	sort.Slice(p.Add, func(i, j int) bool { return p.Add[i].NodeID < p.Add[j].NodeID })
	sort.Slice(p.RemoveAfterReadback, func(i, j int) bool { return p.RemoveAfterReadback[i].RecordID < p.RemoveAfterReadback[j].RecordID })
	return p, nil
}
