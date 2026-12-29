// The node agent represents one physical site, not one API replica. It uses
// the local Kubernetes API; it never handles public or compute traffic.
package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"os/signal"
	"strings"
	"syscall"
	"time"
)

const listen = "127.0.0.1:8081"
const tokenDir = "/var/run/secrets/taskforge-kube-api/"

func main() {
	if err := run(); err != nil {
		log.Printf("node-agent failed: %v", err)
		os.Exit(1)
	}
}
func run() error {
	if len(os.Args) > 1 {
		switch os.Args[1] {
		case "etcd-stage":
			if len(os.Args) != 2 {
				return errors.New("unexpected arguments")
			}
			return stageEtcdCredentials()
		case "etcd-transfer-leader":
			if len(os.Args) != 3 {
				return errors.New("expected target member name")
			}
			return runEtcdTransferLeader(os.Args[2])
		case "etcd-status":
			if len(os.Args) != 2 {
				return errors.New("unexpected arguments")
			}
			return runEtcdStatus()
		case "host-metrics":
			if len(os.Args) != 2 {
				return errors.New("unexpected arguments")
			}
			return runHostMetrics()
		case "probe", "status", "alive":
			path := "/ready"
			if os.Args[1] == "alive" {
				path = "/health"
			}
			if os.Args[1] == "status" {
				path = "/status"
			}
			if len(os.Args) != 2 {
				return errors.New("unexpected arguments")
			}
			timeout := 8 * time.Second
			if os.Args[1] == "status" {
				timeout = 28 * time.Second
			}
			c := &http.Client{Timeout: timeout, Transport: &http.Transport{Proxy: nil}}
			r, err := c.Get("http://" + listen + path)
			if err != nil {
				return errors.New("agent unavailable")
			}
			defer r.Body.Close()
			if r.StatusCode != 200 {
				return fmt.Errorf("agent returned %d", r.StatusCode)
			}
			if os.Args[1] == "status" {
				_, err = io.Copy(os.Stdout, r.Body)
				return err
			}
			return nil
		case "dns-plan":
			if len(os.Args) != 2 {
				return errors.New("unexpected arguments")
			}
			var input dnsInput
			if err := decodeStrict(io.LimitReader(os.Stdin, 1<<20), &input); err != nil {
				return errors.New("invalid DNS planning input")
			}
			plan, err := planDNS(input)
			if err != nil {
				return err
			}
			return json.NewEncoder(os.Stdout).Encode(plan)
		default:
			return errors.New("unknown command")
		}
	}
	nodeName, nodeID := os.Getenv("NODE_NAME"), os.Getenv("NODE_ID")
	namespace, dbNamespace := os.Getenv("APP_NAMESPACE"), os.Getenv("DB_NAMESPACE")
	// The lab uses the stable Kubernetes node name; production must provision
	// an explicit operator-assigned ID rather than relying on Pod identity.
	if nodeID == "" {
		nodeID = nodeName
	}
	if !validID(nodeName) || !validID(nodeID) || !validID(namespace) || (dbNamespace != "" && (!validID(dbNamespace) || namespace == dbNamespace)) {
		return errors.New("invalid node or namespace configuration")
	}
	ca, err := os.ReadFile(tokenDir + "ca.crt")
	if err != nil {
		return errors.New("Kubernetes CA unavailable")
	}
	pool := x509.NewCertPool()
	if !pool.AppendCertsFromPEM(ca) {
		return errors.New("invalid Kubernetes CA")
	}
	// Use the canonical service DNS name and its trusted CA, never skip TLS
	// verification, follow redirects, or pick an HTTP proxy from the environment.
	client := &http.Client{Timeout: 5 * time.Second, Transport: &http.Transport{TLSClientConfig: &tls.Config{RootCAs: pool, MinVersion: tls.VersionTLS12}}, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	a := &agent{nodeID: nodeID, nodeName: nodeName, namespace: namespace, dbNamespace: dbNamespace, singleCluster: os.Getenv("SINGLE_CLUSTER") == "true", kube: &kubeClient{base: "https://kubernetes.default.svc", client: client, token: func() (string, error) {
		b, e := os.ReadFile(tokenDir + "token")
		return strings.TrimSpace(string(b)), e
	}}}
	srv := &http.Server{Addr: listen, Handler: a.handler(), ReadHeaderTimeout: 3 * time.Second, ReadTimeout: 10 * time.Second, WriteTimeout: 30 * time.Second, IdleTimeout: 30 * time.Second, MaxHeaderBytes: 8192}
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGTERM, syscall.SIGINT)
	defer stop()
	cluster, err := configureCluster(a)
	if err != nil {
		return err
	}
	if cluster != nil {
		go cluster.run(ctx)
	}
	go func() {
		<-ctx.Done()
		shutdown, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = srv.Shutdown(shutdown)
	}()
	log.Printf("node-agent started node=%s", nodeID)
	if err := srv.ListenAndServe(); !errors.Is(err, http.ErrServerClosed) {
		return errors.New("agent listener failed")
	}
	return nil
}

func decodeStrict(r io.Reader, dst any) error {
	d := json.NewDecoder(r)
	d.DisallowUnknownFields()
	if err := d.Decode(dst); err != nil {
		return err
	}
	if d.Decode(new(any)) != io.EOF {
		return errors.New("trailing JSON")
	}
	return nil
}
