package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net"
	"net/netip"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"

	clientv3 "go.etcd.io/etcd/client/v3"
)

// etcdClientConfig accepts only explicit private endpoints and authenticated TLS.
// This helper does not expose a network listener or read a Kubernetes secret.
func etcdClientConfig(endpoint string) (clientv3.Config, error) {
	u, err := url.Parse(endpoint)
	if err != nil || u.Scheme != "https" || u.User != nil || u.Path != "" || u.RawQuery != "" || u.Fragment != "" {
		return clientv3.Config{}, errors.New("etcd endpoint must be a private HTTPS address")
	}
	host, port, err := net.SplitHostPort(u.Host)
	addr, parseErr := netip.ParseAddr(host)
	if err != nil || parseErr != nil || !(addr.IsPrivate() || addr.IsLoopback()) || port != "2379" {
		return clientv3.Config{}, errors.New("invalid private etcd endpoint")
	}
	names := []string{"TASKFORGE_ETCD_CA", "TASKFORGE_ETCD_CERT", "TASKFORGE_ETCD_KEY"}
	paths := make([]string, len(names))
	for i, name := range names {
		paths[i] = os.Getenv(name)
		if !filepath.IsAbs(paths[i]) {
			return clientv3.Config{}, fmt.Errorf("%s must be an absolute path", name)
		}
	}
	ca, err := os.ReadFile(paths[0])
	if err != nil {
		return clientv3.Config{}, errors.New("cannot read etcd CA")
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(ca) {
		return clientv3.Config{}, errors.New("invalid etcd CA")
	}
	certificate, err := tls.LoadX509KeyPair(paths[1], paths[2])
	if err != nil {
		return clientv3.Config{}, errors.New("invalid etcd client credential")
	}
	return clientv3.Config{Endpoints: []string{endpoint}, DialTimeout: 4 * time.Second, TLS: &tls.Config{MinVersion: tls.VersionTLS12, RootCAs: roots, Certificates: []tls.Certificate{certificate}}}, nil
}

type etcdMemberStatus struct {
	Name     string `json:"name"`
	ID       string `json:"id"`
	Endpoint string `json:"endpoint"`
	Leader   bool   `json:"leader"`
	Learner  bool   `json:"learner"`
	Applied  uint64 `json:"raftAppliedIndex"`
	Version  string `json:"version"`
	Healthy  bool   `json:"healthy"`
	Error    string `json:"error,omitempty"`
}

type etcdSnapshot struct {
	Cluster              string             `json:"clusterId"`
	Leader               string             `json:"leaderId"`
	Members              []etcdMemberStatus `json:"members"`
	LockRecoveryRequired bool               `json:"lockRecoveryRequired,omitempty"`
	ControlAvailable     bool               `json:"controlAvailable"`
	OperationLocked      bool               `json:"operationLocked"`
}

// The server may apply a transfer even if the response is lost. Keep the
// operation lock in that case until an operator verifies and clears it.
type uncertainEtcdTransfer struct{ reason string }

func (e uncertainEtcdTransfer) Error() string { return e.reason }

// inspectEtcd reports unavailable members instead of hiding a degraded cluster.
// Membership is owned by K3s itself.
func inspectEtcd(ctx context.Context, endpoint string) (etcdSnapshot, error) {
	cfg, err := etcdClientConfig(endpoint)
	if err != nil {
		return etcdSnapshot{}, err
	}
	c, err := clientv3.New(cfg)
	if err != nil {
		return etcdSnapshot{}, err
	}
	defer c.Close()
	membership, err := c.MemberList(ctx)
	if err != nil {
		return etcdSnapshot{}, fmt.Errorf("cannot read etcd membership: %w", err)
	}
	if membership.Header == nil || len(membership.Members) == 0 {
		return etcdSnapshot{}, errors.New("empty etcd membership")
	}
	snapshot := etcdSnapshot{Cluster: fmt.Sprintf("%016x", membership.Header.ClusterId), Members: []etcdMemberStatus{}}
	var leader uint64
	for _, m := range membership.Members {
		member := etcdMemberStatus{Name: m.Name, ID: fmt.Sprintf("%016x", m.ID), Learner: m.IsLearner}
		if len(m.ClientURLs) != 1 || m.ID == 0 || strings.TrimSpace(m.Name) == "" {
			member.Error = "member endpoint is unavailable"
			snapshot.Members = append(snapshot.Members, member)
			continue
		}
		member.Endpoint = m.ClientURLs[0]
		if _, err := etcdClientConfig(m.ClientURLs[0]); err != nil {
			member.Error = "invalid member endpoint"
			snapshot.Members = append(snapshot.Members, member)
			continue
		}
		memberCtx, cancel := context.WithTimeout(ctx, 3*time.Second)
		status, err := c.Status(memberCtx, m.ClientURLs[0])
		cancel()
		if err != nil {
			member.Error = "member unavailable"
			snapshot.Members = append(snapshot.Members, member)
			continue
		}
		if status.Header == nil || status.Header.ClusterId != membership.Header.ClusterId || status.Header.MemberId != m.ID || status.Leader == 0 || len(status.Errors) > 0 {
			member.Error = "member status is inconsistent or unhealthy"
			snapshot.Members = append(snapshot.Members, member)
			continue
		}
		if leader != 0 && leader != status.Leader {
			return etcdSnapshot{}, errors.New("etcd members disagree about the leader")
		}
		leader = status.Leader
		member.Healthy = true
		member.Applied = status.RaftAppliedIndex
		member.Version = status.Version
		snapshot.Members = append(snapshot.Members, member)
	}
	snapshot.Leader = fmt.Sprintf("%016x", leader)
	found := false
	for i := range snapshot.Members {
		snapshot.Members[i].Leader = snapshot.Members[i].ID == snapshot.Leader
		found = found || snapshot.Members[i].Leader
	}
	if !found {
		return etcdSnapshot{}, errors.New("etcd leader is absent from membership")
	}
	return snapshot, nil
}

func runEtcdStatus() error {
	endpoint := os.Getenv("TASKFORGE_ETCD_ENDPOINT")
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	snapshot, err := inspectEtcd(ctx, endpoint)
	if err != nil {
		return err
	}
	return json.NewEncoder(os.Stdout).Encode(snapshot)
}

// runEtcdTransferLeader changes leadership only on explicit invocation and
// only when every known member has responded consistently. K3s retains
// responsibility for joining and removing members.
func transferEtcdLeader(ctx context.Context, endpoint, targetName string) (etcdSnapshot, error) {
	if !validID(targetName) {
		return etcdSnapshot{}, errors.New("invalid target member name")
	}
	snapshot, err := inspectEtcd(ctx, endpoint)
	if err != nil {
		return etcdSnapshot{}, err
	}
	var leaderEndpoint string
	var leaderApplied uint64
	var target *etcdMemberStatus
	voters := 0
	for i := range snapshot.Members {
		m := &snapshot.Members[i]
		if !m.Healthy {
			return etcdSnapshot{}, errors.New("leadership transfer blocked: an etcd member is unavailable")
		}
		if m.Learner {
			return etcdSnapshot{}, errors.New("leadership transfer blocked while a learner is joining")
		}
		voters++
		if m.Leader {
			leaderEndpoint, leaderApplied = m.Endpoint, m.Applied
		}
		if m.Name == targetName {
			if target != nil {
				return etcdSnapshot{}, errors.New("ambiguous target name")
			}
			target = m
		}
	}
	if voters < 3 || leaderEndpoint == "" || target == nil || target.Leader {
		return etcdSnapshot{}, errors.New("invalid target or insufficient voters")
	}
	if target.Applied < leaderApplied && leaderApplied-target.Applied > 1000 {
		return etcdSnapshot{}, errors.New("target member is behind leader")
	}
	targetID, err := strconv.ParseUint(target.ID, 16, 64)
	if err != nil {
		return etcdSnapshot{}, errors.New("invalid target ID")
	}
	cfg, err := etcdClientConfig(leaderEndpoint)
	if err != nil {
		return etcdSnapshot{}, err
	}
	c, err := clientv3.New(cfg)
	if err != nil {
		return etcdSnapshot{}, err
	}
	defer c.Close()
	status, err := c.Status(ctx, leaderEndpoint)
	if err != nil || status.Header == nil || fmt.Sprintf("%016x", status.Header.ClusterId) != snapshot.Cluster || fmt.Sprintf("%016x", status.Header.MemberId) != snapshot.Leader || status.Header.MemberId != status.Leader {
		return etcdSnapshot{}, errors.New("leader changed before transfer")
	}
	log.Printf("etcd leadership transfer target=%s id=%s", target.Name, target.ID)
	if _, err = c.MoveLeader(ctx, targetID); err != nil {
		return etcdSnapshot{}, uncertainEtcdTransfer{reason: "leadership transfer result is unknown"}
	}
	// The RPC can return before every member observes the new leader.
	for {
		result, inspectErr := inspectEtcd(ctx, endpoint)
		if inspectErr == nil && result.Leader == target.ID {
			return result, nil
		}
		select {
		case <-ctx.Done():
			return etcdSnapshot{}, uncertainEtcdTransfer{reason: "transfer submitted; could not verify the target leader"}
		case <-time.After(500 * time.Millisecond):
		}
	}
}

func guardedEtcdTransfer(ctx context.Context, endpoint, targetName string) (etcdSnapshot, error) {
	lease, err := newOperationLeaseClient()
	if err != nil {
		return etcdSnapshot{}, err
	}
	defer lease.client.CloseIdleConnections()
	lockCtx, lockCancel := context.WithTimeout(ctx, 8*time.Second)
	holder, err := lease.acquire(lockCtx)
	lockCancel()
	if err != nil {
		return etcdSnapshot{}, err
	}
	releaseLock := true
	defer func() {
		if !releaseLock {
			return
		}
		releaseCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		if err := lease.release(releaseCtx, holder); err != nil {
			log.Printf("etcd operation lock release failed: %v", err)
		}
	}()
	operationCtx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	result, err := transferEtcdLeader(operationCtx, endpoint, targetName)
	if err != nil {
		var uncertain uncertainEtcdTransfer
		if errors.As(err, &uncertain) {
			releaseLock = false
		}
		return etcdSnapshot{}, err
	}
	releaseCtx, releaseCancel := context.WithTimeout(context.Background(), 5*time.Second)
	if err := lease.release(releaseCtx, holder); err != nil {
		log.Printf("etcd operation lock release failed: %v", err)
		result.LockRecoveryRequired = true
		result.OperationLocked = true
	}
	releaseCancel()
	releaseLock = false
	result.ControlAvailable = true
	return result, nil
}

func runEtcdTransferLeader(targetName string) error {
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	defer cancel()
	result, err := guardedEtcdTransfer(ctx, os.Getenv("TASKFORGE_ETCD_ENDPOINT"), targetName)
	if err != nil {
		return err
	}
	return json.NewEncoder(os.Stdout).Encode(result)
}
