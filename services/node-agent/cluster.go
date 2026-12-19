package main

import (
	"bytes"
	"context"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"net/netip"
	"net/url"
	"os"
	"regexp"
	"strings"
	"time"
)

type clusterClient struct {
	urls   []string
	nodeID string
	client *http.Client
	token  func() (string, error)
}

type trafficReport struct {
	Health                string            `json:"health"`
	NodeReady             bool              `json:"nodeReady"`
	FullAPIWorkloadsReady bool              `json:"fullApiWorkloadsReady"`
	Capacity              map[string]string `json:"capacity"`
	Allocatable           map[string]string `json:"allocatable"`
	Workloads             []workloadStatus  `json:"workloads"`
	AppliedGeneration     int64             `json:"appliedGeneration"`
	FullAPIDesired        bool              `json:"fullApiDesired"`
	FullAPIApplied        bool              `json:"fullApiApplied"`
	Host                  hostReport        `json:"host"`
	Network               networkReport     `json:"network"`
	ControlError          string            `json:"controlError,omitempty"`
	ObservedAt            time.Time         `json:"observedAt"`
}

func secretFile(path string) func() (string, error) {
	return func() (string, error) {
		if path == "" {
			return "", errors.New("credential path missing")
		}
		b, err := os.ReadFile(path)
		if err != nil || len(b) > 4096 {
			return "", errors.New("credential unavailable")
		}
		return strings.TrimSpace(string(b)), nil
	}
}

// Only operator-provisioned VPN addresses or local Kubernetes service names.
// No dynamic URLs, redirects, public TaskForge hostname or implicit HTTP proxy.
func privateEndpoint(raw string, services []string, base bool) (string, error) {
	u, err := url.Parse(raw)
	if err != nil || u.User != nil || u.Host == "" || u.RawQuery != "" || u.Fragment != "" || u.Opaque != "" || (u.Scheme != "http" && u.Scheme != "https") {
		return "", errors.New("invalid private endpoint")
	}
	if base && u.Path != "" && u.Path != "/" {
		return "", errors.New("cluster control endpoint must be an origin")
	}
	allowed := false
	if ip, e := netip.ParseAddr(u.Hostname()); e == nil {
		allowed = ip.IsPrivate() && !ip.IsLoopback() && ip.Zone() == ""
	}
	for _, name := range services {
		if u.Hostname() == name {
			allowed = true
		}
	}
	if !allowed {
		return "", errors.New("endpoint outside private network")
	}
	return strings.TrimRight(u.String(), "/"), nil
}

var nodeIDPattern = regexp.MustCompile(`^[a-z0-9]([a-z0-9-]{0,62}[a-z0-9])?$`)

func newClusterClient(nodeID string, raw, tokenPath string, client *http.Client) (*clusterClient, error) {
	if !nodeIDPattern.MatchString(nodeID) || tokenPath == "" {
		return nil, errors.New("invalid cluster agent identity")
	}
	c := &clusterClient{nodeID: nodeID, client: client, token: secretFile(tokenPath)}
	for _, part := range strings.Split(raw, ",") {
		u, err := privateEndpoint(strings.TrimSpace(part), []string{"observability-api", "observability-api.taskforge-k3s-lab.svc"}, true)
		if err != nil {
			return nil, err
		}
		c.urls = append(c.urls, u)
	}
	if len(c.urls) == 0 || len(c.urls) > 16 {
		return nil, errors.New("invalid cluster endpoint count")
	}
	return c, nil
}

func (c *clusterClient) request(ctx context.Context, method, path string, body any, out any) error {
	token, err := c.token()
	if err != nil || len(token) != 64 {
		return errors.New("node credential unavailable")
	}
	if _, err = hex.DecodeString(token); err != nil {
		return errors.New("invalid node credential")
	}
	var payload []byte
	if body != nil {
		payload, err = json.Marshal(body)
		if err != nil || len(payload) > 131072 {
			return errors.New("invalid node report")
		}
	}
	failures := make([]string, 0, len(c.urls))
	for _, base := range c.urls {
		r, err := http.NewRequestWithContext(ctx, method, base+"/api/internal/cluster-agent/"+c.nodeID+path, bytes.NewReader(payload))
		if err != nil {
			return errors.New("invalid control request")
		}
		r.Header.Set("X-TaskForge-Node-Token", token)
		if body != nil {
			r.Header.Set("Content-Type", "application/json")
		}
		resp, err := c.client.Do(r)
		if err != nil {
			if ctx.Err() != nil {
				return ctx.Err()
			}
			failures = append(failures, fmt.Sprintf("%s: %v", base, err))
			continue
		}
		data, readErr := io.ReadAll(io.LimitReader(resp.Body, (2<<20)+1))
		resp.Body.Close()
		detail := strings.TrimSpace(string(data))
		if len(detail) > 4000 {
			detail = detail[:4000]
		}
		if resp.StatusCode == 401 || resp.StatusCode == 403 || resp.StatusCode == 404 || resp.StatusCode == 409 {
			return fmt.Errorf("control rejected status=%d endpoint=%s response=%s", resp.StatusCode, base, detail)
		}
		if readErr != nil || resp.StatusCode >= 500 {
			failures = append(failures, fmt.Sprintf("%s: status=%d readError=%v response=%s", base, resp.StatusCode, readErr, detail))
			continue
		}
		if resp.StatusCode < 200 || resp.StatusCode >= 300 || len(data) > 2<<20 {
			return fmt.Errorf("invalid control response endpoint=%s status=%d bytes=%d response=%s", base, resp.StatusCode, len(data), detail)
		}
		if out != nil && json.Unmarshal(data, out) != nil {
			return errors.New("invalid control payload")
		}
		return nil
	}
	return fmt.Errorf("all private control endpoints unavailable: %s", strings.Join(failures, " | "))
}
func (c *clusterClient) read(ctx context.Context) (controlView, error) {
	var view controlView
	err := c.request(ctx, http.MethodGet, "/control", nil, &view)
	if err == nil && (view.LocalNodeID != c.nodeID || view.Revision < 1) {
		err = errors.New("invalid control identity")
	}
	return view, err
}
func (a *agent) report(ctx context.Context, client *http.Client, probes []string, view *controlView,
	appliedGeneration int64, controlErr error) trafficReport {
	r := trafficReport{Health: "Unknown", Capacity: map[string]string{}, Allocatable: map[string]string{},
		Workloads: []workloadStatus{}, AppliedGeneration: appliedGeneration, ObservedAt: time.Now().UTC(),
		ControlError: boundedError(controlErr)}
	if view != nil {
		r.FullAPIDesired = effectiveFullAPI(*view)
	}
	s, err := a.observe(ctx)
	if err != nil {
		r.ControlError = joinErrors(r.ControlError, "observe: "+err.Error())
		return r
	}
	r.NodeReady = s.NodeReady
	r.FullAPIWorkloadsReady = s.FullAPIWorkloadsReady
	r.Capacity = s.Capacity
	r.Allocatable = s.Allocatable
	r.Workloads = s.Workloads
	r.FullAPIApplied = s.FullAPIApplied
	r.Host = s.Host
	r.Network = s.Network
	if view == nil {
		r.FullAPIDesired = s.FullAPIDesired
	}
	if !r.FullAPIDesired {
		// An intentionally disabled/draining Full API is not a failed API. Node
		// readiness still matters, but no API probes are required on this node.
		if r.NodeReady {
			r.Health = "Healthy"
		} else {
			r.Health = "Unhealthy"
		}
		return r
	}
	if len(probes) == 0 {
		return r
	} // Workload status alone is not traffic readiness.
	if !s.FullAPIWorkloadsReady {
		r.Health = "Unhealthy"
		return r
	}
	// A shared ClusterIP can answer from another physical node. In a unified
	// cluster probe only this node's ready Pod addresses, otherwise another
	// healthy gateway could conceal a broken local origin.
	if a.singleCluster {
		probes, err = a.localTrafficProbes(ctx)
		if err != nil {
			r.ControlError = joinErrors(r.ControlError, "local traffic probes: "+err.Error())
			return r
		}
	}
	// Independent service health checks run in parallel, bounded by the cycle deadline.
	results := make(chan bool, len(probes))
	for _, probe := range probes {
		go func(probe string) {
			q, e := http.NewRequestWithContext(ctx, http.MethodGet, probe, nil)
			if e != nil {
				results <- false
				return
			}
			resp, e := client.Do(q)
			if e != nil {
				results <- false
				return
			}
			resp.Body.Close()
			results <- resp.StatusCode == 200
		}(probe)
	}
	r.Health = "Healthy"
	for range probes {
		if !<-results {
			r.Health = "Unhealthy"
		}
	}
	if ctx.Err() != nil {
		r.Health = "Unknown"
	}
	return r
}

type clusterLoop struct {
	a           *agent
	control     *clusterClient
	probes      []string
	cf          *cloudflare
	allowWrites bool
}

func (l *clusterLoop) run(ctx context.Context) {
	for ctx.Err() == nil {
		cycle, cancel := context.WithTimeout(ctx, 35*time.Second)
		var view controlView
		var viewOK bool
		var appliedGeneration int64
		controller, err := l.control.read(cycle)
		if err != nil {
			err = fmt.Errorf("read desired state: %w", err)
			log.Printf("node control read failed node=%s error=%v", l.a.nodeID, err)
		} else {
			view, viewOK = controller, true
			appliedGeneration, err = l.a.applyDesired(cycle, view)
			if err != nil {
				appliedGeneration = 0
				err = fmt.Errorf("apply desired state: %w", err)
				log.Printf("node desired-state reconcile failed node=%s generation=%d error=%v", l.a.nodeID, view.Generation, err)
			}
		}
		var current *controlView
		if viewOK {
			current = &view
		}
		report := l.a.report(cycle, l.control.client, l.probes, current, appliedGeneration, err)
		if reportErr := l.control.request(cycle, http.MethodPost, "/report", report, nil); reportErr != nil {
			log.Printf("node report failed node=%s error=%v", l.a.nodeID, reportErr)
		}
		// DNS is an independent reconciliation stage. It still requires fresh
		// DB-backed control reads before every mutation and never reuses report health.
		if l.cf != nil {
			p, dnsErr := reconcileCloudflare(cycle, l.cf, l.control.read, l.a.nodeID, l.allowWrites)
			if dnsErr != nil {
				log.Printf("DNS reconciliation failed node=%s error=%v", l.a.nodeID, dnsErr)
			} else if p.Blocked != "not_active_controller" {
				log.Printf("DNS reconciliation revision=%d add=%d remove=%d blocked=%s", p.Revision, len(p.Add), len(p.RemoveAfterReadback), p.Blocked)
			}
		}
		cancel()
		select {
		case <-ctx.Done():
			return
		case <-time.After(10 * time.Second):
		}
	}
}

func configureCluster(a *agent) (*clusterLoop, error) {
	raw := os.Getenv("CLUSTER_CONTROL_URLS")
	if raw == "" {
		return nil, nil
	}
	if os.Getenv("NODE_ID") == "" {
		return nil, errors.New("explicit NODE_ID required for distributed mode")
	}
	client := &http.Client{Timeout: 5 * time.Second, Transport: &http.Transport{Proxy: nil}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	c, err := newClusterClient(a.nodeID, raw, os.Getenv("CLUSTER_AGENT_TOKEN_FILE"), client)
	if err != nil {
		return nil, err
	}
	l := &clusterLoop{a: a, control: c, allowWrites: os.Getenv("CLOUDFLARE_ALLOW_WRITES") == "true"}
	if os.Getenv("CLUSTER_TRAFFIC_PROBES") == "true" {
		for _, name := range fullAPI {
			port, path := "8080", "/health/ready"
			if name == "front" {
				port, path = "80", "/health"
			}
			if name == "local-gateway" {
				path = "/health/gateway"
			}
			l.probes = append(l.probes, "http://"+name+":"+port+path)
		}
	}
	if zone := os.Getenv("CLOUDFLARE_ZONE_ID"); zone != "" {
		host, owner, token := os.Getenv("CLOUDFLARE_HOSTNAME"), os.Getenv("CLOUDFLARE_OWNER_TAG"), os.Getenv("CLOUDFLARE_API_TOKEN_FILE")
		if !hexID.MatchString(zone) || !validID(host) || !strings.Contains(host, ".") || !ownerTagPattern.MatchString(owner) || token == "" {
			return nil, errors.New("invalid Cloudflare config")
		}
		l.cf = &cloudflare{base: "https://api.cloudflare.com/client/v4", zone: zone, hostname: host, ownerTag: owner, client: client, token: secretFile(token)}
	} else if l.allowWrites {
		return nil, errors.New("Cloudflare credentials required for writes")
	}
	return l, nil
}
