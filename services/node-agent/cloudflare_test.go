package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
)

const recordA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
const recordB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
const recordForeign = "cccccccccccccccccccccccccccccccc"

func cfFixture(t *testing.T, rows []cfRecord) (*cloudflare, *[]string) {
	t.Helper()
	ops := []string{}
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer test-cloudflare-token" {
			t.Error("missing credential")
			w.WriteHeader(403)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		switch r.Method {
		case "GET":
			if r.URL.Query().Get("name.exact") != "stage.example.com" || r.URL.Query().Get("type") != "A" {
				t.Error("unscoped list")
			}
			json.NewEncoder(w).Encode(map[string]any{"success": true, "result": rows, "result_info": map[string]int{"page": 1, "total_pages": 1}})
		case "POST":
			var b struct {
				Name, Type, Content string
				Proxied             bool
				Tags                []string
				TTL                 int
			}
			json.NewDecoder(r.Body).Decode(&b)
			if b.Name != "stage.example.com" || b.Type != "A" || !b.Proxied || b.TTL != 1 {
				t.Errorf("bad addition %+v", b)
			}
			ops = append(ops, "add:"+b.Content)
			row := cfRecord{dnsRecord{recordB, b.Name, b.Type, b.Content, b.Proxied}, b.Tags}
			rows = append(rows, row)
			json.NewEncoder(w).Encode(map[string]any{"success": true, "result": row})
		case "DELETE":
			id := r.URL.Path[strings.LastIndex(r.URL.Path, "/")+1:]
			ops = append(ops, "delete:"+id)
			for i, x := range rows {
				if x.ID == id {
					rows = append(rows[:i], rows[i+1:]...)
					break
				}
			}
			json.NewEncoder(w).Encode(map[string]any{"success": true, "result": map[string]string{"id": id}})
		default:
			w.WriteHeader(405)
		}
	}))
	t.Cleanup(srv.Close)
	return &cloudflare{base: srv.URL, zone: strings.Repeat("d", 32), hostname: "stage.example.com", ownerTag: "taskforge-cluster:stage", client: srv.Client(), token: func() (string, error) { return "test-cloudflare-token", nil }}, &ops
}
func initialCFView() controlView {
	in := fixture()
	in.Records = nil
	in.OwnedRecordIDs = nil
	in.Mode = "Auto"
	in.Nodes[0].Health = "Unhealthy"
	return controlView{dnsInput: in, OwnerTag: "taskforge-cluster:stage"}
}
func initialCFRows() []cfRecord {
	return []cfRecord{{dnsRecord{recordA, "stage.example.com", "A", "192.0.2.1", true}, []string{"taskforge-cluster:stage", "taskforge-node:a"}}, {dnsRecord{recordForeign, "stage.example.com", "A", "192.0.2.99", true}, nil}}
}
func TestCloudflareAddsAndReadsBackBeforeRemoving(t *testing.T) {
	c, ops := cfFixture(t, initialCFRows())
	read := func(context.Context) (controlView, error) { return initialCFView(), nil }
	p, e := reconcileCloudflare(context.Background(), c, read, "a", true)
	if e != nil || p.Blocked != "" || len(*ops) != 2 || (*ops)[0] != "add:192.0.2.2" || (*ops)[1] != "delete:"+recordA {
		t.Fatalf("unexpected operations %v plan=%+v err=%v", *ops, p, e)
	}
	rows, e := c.list(context.Background())
	if e != nil || len(rows) != 2 {
		t.Fatal("wrong final records")
	}
	for _, r := range rows {
		if r.ID == recordForeign {
			return
		}
	}
	t.Fatal("foreign record deleted")
}
func TestCloudflareNoWriteAfterHandoverOrInDryRun(t *testing.T) {
	c, ops := cfFixture(t, initialCFRows())
	count := 0
	read := func(context.Context) (controlView, error) {
		count++
		in := initialCFView()
		if count >= 3 {
			in.ControllerNodeID = "b"
			in.Revision++
		}
		return in, nil
	}
	p, e := reconcileCloudflare(context.Background(), c, read, "a", true)
	if e != nil || p.Blocked != "control_changed" || len(*ops) != 1 {
		t.Fatalf("handover %v %+v %v", *ops, p, e)
	}
	c, ops = cfFixture(t, initialCFRows())
	p, e = reconcileCloudflare(context.Background(), c, func(context.Context) (controlView, error) { v := initialCFView(); v.Mode = "DryRun"; return v, nil }, "a", true)
	if e != nil || len(*ops) != 0 || len(p.Add) != 1 {
		t.Fatalf("dry run %v %+v %v", *ops, p, e)
	}
}
func TestCloudflareNeverRemovesLastManagedOrigin(t *testing.T) {
	c, ops := cfFixture(t, initialCFRows())
	p, e := reconcileCloudflare(context.Background(), c, func(context.Context) (controlView, error) {
		v := initialCFView()
		v.Nodes[1].Health = "Unknown"
		return v, nil
	}, "a", true)
	if e != nil || p.Blocked != "last_origin_fence" || len(*ops) != 0 {
		t.Fatalf("last origin fence %v %+v %v", *ops, p, e)
	}
}
func TestPrivateEndpointsRejectPublicAndRedirectTargets(t *testing.T) {
	for _, raw := range []string{"https://taskforge.by", "http://user:pass@10.0.0.1", "http://127.0.0.1", "http://10.0.0.1/path", "http://10.0.0.1?x=1"} {
		if _, e := privateEndpoint(raw, nil, true); e == nil {
			t.Errorf("accepted %s", raw)
		}
	}
	if _, e := privateEndpoint("http://10.0.0.1:8080", nil, true); e != nil {
		t.Fatal(e)
	}
}

func TestCloudflareFailuresNeverRemoveOldOrigin(t *testing.T) {
	for _, scenario := range []string{"list-error", "add-error", "readback-error", "timeout", "not-controller"} {
		t.Run(scenario, func(t *testing.T) {
			var mu sync.Mutex
			var operations []string
			lists := 0
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				mu.Lock()
				operations = append(operations, r.Method)
				mu.Unlock()
				w.Header().Set("Content-Type", "application/json")
				switch r.Method {
				case http.MethodGet:
					lists++
					if scenario == "timeout" {
						time.Sleep(100 * time.Millisecond)
						return
					}
					if scenario == "list-error" || (scenario == "readback-error" && lists == 2) {
						http.Error(w, "unavailable", http.StatusServiceUnavailable)
						return
					}
					_ = json.NewEncoder(w).Encode(map[string]any{"success": true, "result": initialCFRows(), "result_info": map[string]int{"page": 1, "total_pages": 1}})
				case http.MethodPost:
					if scenario == "add-error" {
						http.Error(w, "denied", http.StatusForbidden)
						return
					}
					_ = json.NewEncoder(w).Encode(map[string]any{"success": true, "result": map[string]string{"id": recordB}})
				default:
					t.Error("unexpected DNS mutation", r.Method)
					w.WriteHeader(http.StatusInternalServerError)
				}
			}))
			defer srv.Close()
			c := &cloudflare{base: srv.URL, zone: strings.Repeat("d", 32), hostname: "stage.example.com", ownerTag: "taskforge-cluster:stage", client: srv.Client(), token: func() (string, error) { return "test-cloudflare-token", nil }}
			timeout := time.Second
			if scenario == "timeout" {
				timeout = 20 * time.Millisecond
			}
			ctx, cancel := context.WithTimeout(context.Background(), timeout)
			defer cancel()
			read := func(context.Context) (controlView, error) {
				v := initialCFView()
				if scenario == "not-controller" {
					v.ControllerNodeID = "b"
				}
				return v, nil
			}
			plan, err := reconcileCloudflare(ctx, c, read, "a", true)
			mu.Lock()
			defer mu.Unlock()
			if scenario == "not-controller" {
				if err != nil || plan.Blocked != "not_active_controller" || len(operations) != 0 {
					t.Fatalf("non-controller accessed DNS: %v %+v %v", operations, plan, err)
				}
			} else if err == nil {
				t.Fatalf("expected failure for %s", scenario)
			}
			for _, op := range operations {
				if op == http.MethodDelete {
					t.Fatalf("removed an origin after %s: %v", scenario, operations)
				}
			}
		})
	}
}
