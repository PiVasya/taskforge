package main

import "testing"

func fixture() dnsInput {
	return dnsInput{LocalNodeID: "a", ControllerNodeID: "a", Revision: 4, Mode: "DryRun", Hostname: "stage.example.com", Nodes: []dnsNode{{ID: "a", OriginIP: "192.0.2.1", FullAPI: true, Enabled: true, Health: "Healthy"}, {ID: "b", OriginIP: "192.0.2.2", FullAPI: true, Enabled: true, Health: "Healthy"}, {ID: "c", Enabled: true, Health: "Healthy"}}, Records: []dnsRecord{{ID: "a-record", Name: "stage.example.com", Type: "A", Content: "192.0.2.1", Proxied: true}, {ID: "unrelated", Name: "stage.example.com", Type: "TXT", Content: "keep"}}, OwnedRecordIDs: map[string]string{"a-record": "a"}}
}
func TestDNSDryRunHandoverAndLastOrigin(t *testing.T) {
	in := fixture()
	p, e := planDNS(in)
	if e != nil || len(p.Add) != 1 || p.Add[0].NodeID != "b" || len(p.RemoveAfterReadback) != 0 {
		t.Fatalf("bad initial plan %+v %v", p, e)
	}
	in.LocalNodeID = "b"
	p, e = planDNS(in)
	if e != nil || p.Blocked != "not_controller" || len(p.Add) != 0 {
		t.Fatal("noncontroller allowed")
	}
	in.LocalNodeID = "a"
	in.Nodes[0].Health = "Unhealthy"
	in.Nodes[1].Health = "Unknown"
	p, e = planDNS(in)
	if e != nil || p.Blocked != "last_origin_fence" || len(p.RemoveAfterReadback) != 0 {
		t.Fatal("last origin removed")
	}
	in.Nodes[1].Health = "Healthy"
	p, e = planDNS(in)
	if e != nil || len(p.Add) != 1 || len(p.RemoveAfterReadback) != 1 || p.RemoveAfterReadback[0].RecordID != "a-record" {
		t.Fatal("add before remove plan incorrect")
	}
}
func TestDNSUnknownAndForeignRecords(t *testing.T) {
	in := fixture()
	in.Nodes[0].Health = "Unknown"
	p, e := planDNS(in)
	if e != nil || len(p.RemoveAfterReadback) != 0 {
		t.Fatal("unknown origin removed")
	}
	in.Nodes[0].Draining = true
	p, e = planDNS(in)
	if e != nil || len(p.RemoveAfterReadback) != 1 {
		t.Fatal("draining origin retained")
	}
	in.Records = append(in.Records, dnsRecord{ID: "foreign", Name: in.Hostname, Type: "A", Content: "192.0.2.2", Proxied: true})
	if _, e = planDNS(in); e == nil {
		t.Fatal("foreign record implicitly adopted")
	}
	in.OwnedRecordIDs["unrelated"] = "a"
	if _, e = planDNS(in); e == nil {
		t.Fatal("non-A record accepted")
	}
}
func TestDNSOffAndAutoForbidden(t *testing.T) {
	in := fixture()
	in.Mode = "Off"
	p, e := planDNS(in)
	if e != nil || p.Blocked != "dns_off" || len(p.Add) != 0 {
		t.Fatal("off plan active")
	}
	in.Mode = "Auto"
	if _, e = planDNS(in); e == nil {
		t.Fatal("auto allowed")
	}
}
