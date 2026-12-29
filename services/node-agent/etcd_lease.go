package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"strings"
	"time"
)

const etcdLeaseName = "taskforge-etcd-operation"
const etcdLeaseSeconds = 60

type operationLease struct {
	Metadata struct {
		ResourceVersion string `json:"resourceVersion"`
	} `json:"metadata"`
	Spec struct {
		HolderIdentity       string     `json:"holderIdentity"`
		LeaseDurationSeconds int        `json:"leaseDurationSeconds"`
		RenewTime            *time.Time `json:"renewTime"`
	} `json:"spec"`
}

type operationLeaseClient struct {
	client    *http.Client
	path      string
	tokenFile string
}

func newOperationLeaseClient() (*operationLeaseClient, error) {
	namespace := os.Getenv("TASKFORGE_CONTROL_NAMESPACE")
	if !validID(namespace) || strings.Contains(namespace, ".") {
		return nil, errors.New("invalid control namespace")
	}
	tokenFile := "/var/run/secrets/taskforge-kube-api/token"
	ca, err := os.ReadFile("/var/run/secrets/taskforge-kube-api/ca.crt")
	if err != nil {
		return nil, errors.New("Kubernetes CA unavailable")
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(ca) {
		return nil, errors.New("invalid Kubernetes CA")
	}
	transport := &http.Transport{Proxy: nil, TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12, RootCAs: roots}}
	return &operationLeaseClient{client: &http.Client{Timeout: 5 * time.Second, Transport: transport, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}, path: "https://kubernetes.default.svc/apis/coordination.k8s.io/v1/namespaces/" + url.PathEscape(namespace) + "/leases/" + etcdLeaseName, tokenFile: tokenFile}, nil
}

func (l *operationLeaseClient) request(ctx context.Context, method string, body any) (operationLease, time.Time, error) {
	var payload io.Reader
	if body != nil {
		raw, err := json.Marshal(body)
		if err != nil {
			return operationLease{}, time.Time{}, err
		}
		payload = bytes.NewReader(raw)
	}
	req, err := http.NewRequestWithContext(ctx, method, l.path, payload)
	if err != nil {
		return operationLease{}, time.Time{}, errors.New("invalid lease request")
	}
	token, err := os.ReadFile(l.tokenFile)
	if err != nil || len(token) > 16384 || strings.TrimSpace(string(token)) == "" {
		return operationLease{}, time.Time{}, errors.New("Kubernetes token unavailable")
	}
	req.Header.Set("Authorization", "Bearer "+strings.TrimSpace(string(token)))
	if body != nil {
		req.Header.Set("Content-Type", "application/merge-patch+json")
	}
	resp, err := l.client.Do(req)
	if err != nil {
		return operationLease{}, time.Time{}, errors.New("Kubernetes lease unavailable")
	}
	defer resp.Body.Close()
	if resp.StatusCode < 200 || resp.StatusCode >= 300 {
		return operationLease{}, time.Time{}, fmt.Errorf("Kubernetes lease returned HTTP %d", resp.StatusCode)
	}
	serverTime, err := http.ParseTime(resp.Header.Get("Date"))
	if err != nil {
		return operationLease{}, time.Time{}, errors.New("Kubernetes API did not provide server time")
	}
	var lease operationLease
	if err := json.NewDecoder(io.LimitReader(resp.Body, 65536)).Decode(&lease); err != nil || lease.Metadata.ResourceVersion == "" {
		return operationLease{}, time.Time{}, errors.New("invalid Kubernetes lease")
	}
	return lease, serverTime.UTC(), nil
}

func (l *operationLeaseClient) acquire(ctx context.Context) (string, error) {
	lease, now, err := l.request(ctx, http.MethodGet, nil)
	if err != nil {
		return "", err
	}
	// Do not steal a lock based on wall clocks: K3s API servers may be
	// desynchronised. A crashed holder requires explicit recovery.
	if lease.Spec.HolderIdentity != "" {
		return "", errors.New("an etcd operation is active or requires recovery")
	}
	raw := make([]byte, 16)
	if _, err = rand.Read(raw); err != nil {
		return "", errors.New("cannot create operation identity")
	}
	holder := hex.EncodeToString(raw)
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": lease.Metadata.ResourceVersion}, "spec": map[string]any{"holderIdentity": holder, "leaseDurationSeconds": etcdLeaseSeconds, "renewTime": now.Format("2006-01-02T15:04:05.000000Z07:00")}}
	updated, _, err := l.request(ctx, http.MethodPatch, patch)
	if err != nil {
		return "", err
	}
	if updated.Spec.HolderIdentity != holder {
		return "", errors.New("etcd operation lease was not acquired")
	}
	return holder, nil
}
func (l *operationLeaseClient) release(ctx context.Context, holder string) error {
	lease, _, err := l.request(ctx, http.MethodGet, nil)
	if err != nil {
		return err
	}
	if lease.Spec.HolderIdentity != holder {
		return errors.New("etcd operation lease holder changed")
	}
	patch := map[string]any{"metadata": map[string]any{"resourceVersion": lease.Metadata.ResourceVersion}, "spec": map[string]any{"holderIdentity": "", "renewTime": nil}}
	_, _, err = l.request(ctx, http.MethodPatch, patch)
	return err
}
