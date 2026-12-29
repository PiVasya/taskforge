package main

import (
	"crypto/tls"
	"crypto/x509"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
)

// stageEtcdCredentials runs only in a short-lived root init container. The
// main process sees the resulting memory volume read-only as its unprivileged
// group; the three hostPath mounts are not mounted into the main container.
func stageEtcdCredentials() error {
	const source = "/run/taskforge-etcd-source"
	const dest = "/run/taskforge-etcd"
	names := []string{"server-ca.crt", "client.crt", "client.key"}
	files := make(map[string][]byte, len(names))
	for _, name := range names {
		f, err := os.Open(filepath.Join(source, name))
		if err != nil {
			return fmt.Errorf("cannot read %s", name)
		}
		data, err := io.ReadAll(io.LimitReader(f, 65537))
		_ = f.Close()
		if err != nil || len(data) == 0 || len(data) > 65536 {
			return fmt.Errorf("invalid %s", name)
		}
		files[name] = data
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(files[names[0]]) {
		return errors.New("invalid etcd CA")
	}
	if _, err := tls.X509KeyPair(files[names[1]], files[names[2]]); err != nil {
		return errors.New("invalid etcd client credential")
	}
	for _, name := range names {
		tmp, err := os.CreateTemp(dest, ".etcd-credential-")
		if err != nil {
			return errors.New("cannot stage etcd credential")
		}
		tmpName := tmp.Name()
		if err = tmp.Chmod(0640); err == nil {
			_, err = tmp.Write(files[name])
		}
		if closeErr := tmp.Close(); err == nil {
			err = closeErr
		}
		if err == nil {
			err = os.Rename(tmpName, filepath.Join(dest, name))
		}
		if err != nil {
			_ = os.Remove(tmpName)
			return errors.New("cannot stage etcd credential")
		}
	}
	return nil
}
