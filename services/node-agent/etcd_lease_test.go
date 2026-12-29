package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
)

func TestOperationLeaseDoesNotStealAndReleasesOnlyItsHolder(t *testing.T) {
	var current operationLease
	current.Metadata.ResourceVersion = "1"
	patches := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer example-token" {
			t.Error("missing Kubernetes bearer token")
		}
		if r.Method == http.MethodPatch {
			var patch struct {
				Metadata struct {
					ResourceVersion string `json:"resourceVersion"`
				} `json:"metadata"`
				Spec struct {
					HolderIdentity string `json:"holderIdentity"`
				} `json:"spec"`
			}
			if err := json.NewDecoder(r.Body).Decode(&patch); err != nil {
				t.Fatal(err)
			}
			if patch.Metadata.ResourceVersion != current.Metadata.ResourceVersion {
				http.Error(w, "conflict", http.StatusConflict)
				return
			}
			current.Spec.HolderIdentity = patch.Spec.HolderIdentity
			current.Metadata.ResourceVersion = "2"
			patches++
		}
		_ = json.NewEncoder(w).Encode(current)
	}))
	defer server.Close()
	path := filepath.Join(t.TempDir(), "token")
	if err := os.WriteFile(path, []byte("example-token"), 0600); err != nil {
		t.Fatal(err)
	}
	lease := &operationLeaseClient{client: server.Client(), path: server.URL, tokenFile: path}
	holder, err := lease.acquire(context.Background())
	if err != nil || holder == "" {
		t.Fatalf("acquire: %v", err)
	}
	if _, err := lease.acquire(context.Background()); err == nil {
		t.Fatal("active lock was stolen")
	}
	if err := lease.release(context.Background(), "another-holder"); err == nil {
		t.Fatal("released another holder's lock")
	}
	if err := lease.release(context.Background(), holder); err != nil {
		t.Fatalf("release: %v", err)
	}
	if current.Spec.HolderIdentity != "" || patches != 2 {
		t.Fatalf("lock=%q patches=%d", current.Spec.HolderIdentity, patches)
	}
}
