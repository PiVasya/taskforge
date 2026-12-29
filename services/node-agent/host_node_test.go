package main

import "testing"

func TestHostNodeRejectsExternalEtcd(t *testing.T) {
	for _, test := range []struct {
		config string
		ok     bool
	}{
		{"node-name: node1\nserver: https://10.80.0.1:6443\n", true},
		{"# disable-etcd: true\ncluster-init: true\n", true},
		{"disable-etcd: true\n", false},
		{"node-name: node1\n", false},
		{"datastore-endpoint: https://10.80.0.1:2379\n", false},
	} {
		err := validateEmbeddedEtcdConfig(test.config)
		if (err == nil) != test.ok {
			t.Fatalf("config %q: %v", test.config, err)
		}
	}
}
