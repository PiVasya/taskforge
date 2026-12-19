package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"net/url"
	"regexp"
	"strings"
)

var hexID = regexp.MustCompile(`^[0-9a-f]{32}$`)
var ownerTagPattern = regexp.MustCompile(`^taskforge-cluster:[a-z0-9-]{1,63}$`)

// Only the explicitly configured hostname and tagged A records belong to this
// controller. An operator must explicitly adopt pre-existing records by tagging
// them. The zone token is never shared with an API or another worker.
type cloudflare struct {
	base, zone, hostname, ownerTag string
	client                         *http.Client
	token                          func() (string, error)
}
type cfRecord struct {
	dnsRecord
	Tags []string `json:"tags"`
}
type cfPage struct {
	Success bool            `json:"success"`
	Result  json.RawMessage `json:"result"`
	Info    struct {
		Page       int `json:"page"`
		TotalPages int `json:"total_pages"`
	} `json:"result_info"`
}

func (c *cloudflare) call(ctx context.Context, method, suffix string, body any) (cfPage, error) {
	var page cfPage
	var reader io.Reader
	if body != nil {
		b, err := json.Marshal(body)
		if err != nil {
			return page, err
		}
		reader = bytes.NewReader(b)
	}
	if !hexID.MatchString(c.zone) {
		return page, errors.New("invalid Cloudflare zone")
	}
	token, err := c.token()
	if err != nil || len(token) < 16 || strings.ContainsAny(token, "\r\n") {
		return page, errors.New("Cloudflare credential unavailable")
	}
	r, err := http.NewRequestWithContext(ctx, method, c.base+"/zones/"+c.zone+"/dns_records"+suffix, reader)
	if err != nil {
		return page, errors.New("invalid Cloudflare request")
	}
	r.Header.Set("Authorization", "Bearer "+token)
	if body != nil {
		r.Header.Set("Content-Type", "application/json")
	}
	resp, err := c.client.Do(r)
	if err != nil {
		return page, errors.New("Cloudflare request outcome unknown")
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return page, fmt.Errorf("Cloudflare status %d", resp.StatusCode)
	}
	data, err := io.ReadAll(io.LimitReader(resp.Body, (4<<20)+1))
	if err != nil || len(data) > 4<<20 || json.Unmarshal(data, &page) != nil || !page.Success || len(page.Result) == 0 {
		return page, errors.New("invalid Cloudflare response")
	}
	return page, nil
}

func (c *cloudflare) list(ctx context.Context) ([]cfRecord, error) {
	if !ownerTagPattern.MatchString(c.ownerTag) || !validID(c.hostname) || !strings.Contains(c.hostname, ".") {
		return nil, errors.New("invalid DNS scope")
	}
	var all []cfRecord
	for n := 1; n <= 128; n++ {
		q := url.Values{"name.exact": {c.hostname}, "type": {"A"}, "per_page": {"100"}, "page": {fmt.Sprint(n)}}
		page, err := c.call(ctx, http.MethodGet, "?"+q.Encode(), nil)
		if err != nil {
			return nil, err
		}
		var rows []cfRecord
		if json.Unmarshal(page.Result, &rows) != nil || rows == nil || page.Info.Page != n || page.Info.TotalPages < 0 || page.Info.TotalPages > 128 {
			return nil, errors.New("invalid DNS page")
		}
		for _, row := range rows {
			if !hexID.MatchString(row.ID) || row.Name != c.hostname || row.Type != "A" || !ipv4(row.Content) {
				return nil, errors.New("unexpected DNS record")
			}
		}
		all = append(all, rows...)
		if n >= page.Info.TotalPages {
			return all, nil
		}
	}
	return nil, errors.New("incomplete DNS inventory")
}

func (c *cloudflare) owner(r cfRecord) (string, error) {
	owned := false
	var node string
	for _, tag := range r.Tags {
		if tag == c.ownerTag {
			owned = true
		}
		if strings.HasPrefix(tag, "taskforge-node:") {
			if node != "" {
				return "", errors.New("ambiguous node tag")
			}
			node = strings.TrimPrefix(tag, "taskforge-node:")
		}
	}
	if !owned {
		return "", nil
	}
	if !validID(node) || !r.Proxied || r.Name != c.hostname || r.Type != "A" {
		return "", errors.New("invalid owned record")
	}
	return node, nil
}

func (c *cloudflare) add(ctx context.Context, change dnsChange) error {
	if !validID(change.NodeID) || !ipv4(change.IP) {
		return errors.New("invalid DNS addition")
	}
	_, err := c.call(ctx, http.MethodPost, "", map[string]any{"name": c.hostname, "type": "A", "content": change.IP, "proxied": true, "ttl": 1, "tags": []string{c.ownerTag, "taskforge-node:" + change.NodeID}})
	return err
}

func (c *cloudflare) remove(ctx context.Context, record cfRecord, change dnsChange) error {
	if !hexID.MatchString(change.RecordID) || record.ID != change.RecordID || record.Content != change.IP {
		return errors.New("invalid DNS removal")
	}
	node, err := c.owner(record)
	if err != nil || node != change.NodeID {
		return errors.New("record ownership changed")
	}
	_, err = c.call(ctx, http.MethodDelete, "/"+record.ID, nil)
	return err
}

type controlView struct {
	dnsInput
	OwnerTag        string            `json:"ownerTag"`
	Generation      int64             `json:"generation"`
	LocalFullAPI    bool              `json:"localFullApi"`
	LocalCompute    bool              `json:"localCompute"`
	LocalEnabled    bool              `json:"localEnabled"`
	LocalDraining   bool              `json:"localDraining"`
	ComputeReplicas map[string]int    `json:"computeReplicas"`
	ComputeRestarts map[string]string `json:"computeRestarts"`
}

type controlReader func(context.Context) (controlView, error)

func cloudflarePlan(c *cloudflare, view controlView, rows []cfRecord) (dnsPlan, error) {
	in := view.dnsInput
	in.Mode = "DryRun"
	in.Records = []dnsRecord{}
	in.OwnedRecordIDs = map[string]string{}
	if view.Hostname != c.hostname || view.OwnerTag != c.ownerTag {
		return dnsPlan{}, errors.New("DNS scope mismatch")
	}
	for _, row := range rows {
		in.Records = append(in.Records, row.dnsRecord)
		node, err := c.owner(row)
		if err != nil {
			return dnsPlan{}, err
		}
		if node != "" {
			in.OwnedRecordIDs[row.ID] = node
		}
	}
	return planDNS(in)
}

// A fresh DB-backed control view is required before EACH mutation. Cloudflare
// cannot atomically fence an already sent external HTTP request; convergence
// is achieved by readback and repeating reconciliation, not by blind retries.
func reconcileCloudflare(ctx context.Context, c *cloudflare, read controlReader, localID string, allowWrites bool) (dnsPlan, error) {
	initial, err := read(ctx)
	if err != nil {
		return dnsPlan{}, err
	}
	if initial.Mode == "Off" || initial.ControllerNodeID != localID || initial.LocalNodeID != localID {
		return dnsPlan{Blocked: "not_active_controller"}, nil
	}
	if initial.Mode != "Auto" && initial.Mode != "DryRun" {
		return dnsPlan{}, errors.New("invalid DNS mode")
	}
	for i := 0; i < 32; i++ {
		rows, err := c.list(ctx)
		if err != nil {
			return dnsPlan{}, err
		}
		view, err := read(ctx)
		if err != nil {
			return dnsPlan{}, err
		}
		if view.Revision != initial.Revision || view.Mode != initial.Mode || view.ControllerNodeID != localID || view.LocalNodeID != localID {
			return dnsPlan{Blocked: "control_changed"}, nil
		}
		p, err := cloudflarePlan(c, view, rows)
		if err != nil {
			return p, err
		}
		if view.Mode == "DryRun" {
			return p, nil
		}
		if !allowWrites {
			return dnsPlan{Blocked: "local_writes_disabled"}, nil
		}
		if len(p.Add) == 0 && len(p.RemoveAfterReadback) == 0 {
			return p, nil
		}
		if len(p.Add) > 0 {
			change := p.Add[0]
			if err = c.add(ctx, change); err != nil {
				return p, err
			}
			// Confirm that the new origin is actually present before continuing.
			actual, e := c.list(ctx)
			if e != nil {
				return p, e
			}
			found := false
			for _, r := range actual {
				n, e := c.owner(r)
				if e != nil {
					return p, e
				}
				if n == change.NodeID && r.Content == change.IP {
					found = true
				}
			}
			if !found {
				return p, errors.New("DNS addition not confirmed")
			}
			log.Printf("DNS added revision=%d node=%s ip=%s", view.Revision, change.NodeID, change.IP)
			continue
		}
		change := p.RemoveAfterReadback[0]
		found := false
		for _, r := range rows {
			if r.ID == change.RecordID {
				found = true
				if err = c.remove(ctx, r, change); err != nil {
					return p, err
				}
				break
			}
		}
		if !found {
			return p, errors.New("DNS removal record missing")
		}
		actual, e := c.list(ctx)
		if e != nil {
			return p, e
		}
		for _, r := range actual {
			if r.ID == change.RecordID {
				return p, errors.New("DNS removal not confirmed")
			}
		}
		log.Printf("DNS removed revision=%d node=%s record=%s", view.Revision, change.NodeID, change.RecordID)
	}
	return dnsPlan{}, errors.New("DNS mutation budget exhausted")
}
