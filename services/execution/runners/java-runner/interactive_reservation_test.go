package main

import (
	"bufio"
	"encoding/json"
	"net"
	"testing"
	"time"
)

func reservationPeer(t *testing.T, slots chan struct{}, timeout time.Duration) (net.Conn, *bufio.Reader, <-chan bool) {
	t.Helper()
	client, server := net.Pipe()
	done := make(chan bool, 1)
	go func() {
		defer server.Close()
		_, _, accepted := reserveInteractiveStart("java", server, slots, timeout)
		if accepted {
			<-slots
		}
		done <- accepted
	}()
	t.Cleanup(func() { _ = client.Close() })
	_ = client.SetDeadline(time.Now().Add(3 * time.Second))
	return client, bufio.NewReader(client), done
}

func reservationReply(t *testing.T, reader *bufio.Reader) string {
	t.Helper()
	line, err := reader.ReadBytes('\n')
	if err != nil {
		t.Fatal(err)
	}
	var reply struct {
		Type string `json:"type"`
	}
	if err := json.Unmarshal(line, &reply); err != nil {
		t.Fatal(err)
	}
	return reply.Type
}

func TestInteractiveReservationSharesTheJobGateAndReleasesOnDisconnect(t *testing.T) {
	slots := make(chan struct{}, 1)
	first, firstReader, firstDone := reservationPeer(t, slots, time.Second)
	_, _ = first.Write([]byte("{\"type\":\"reserve\"}\n"))
	if got := reservationReply(t, firstReader); got != "reserved" {
		t.Fatalf("first admission: %s", got)
	}
	// HTTP and batch handlers use this same semaphore and must not enter.
	select {
	case slots <- struct{}{}:
		t.Fatal("ordinary job overlapped a reserved sandbox")
	default:
	}
	second, secondReader, secondDone := reservationPeer(t, slots, time.Second)
	_, _ = second.Write([]byte("{\"type\":\"reserve\"}\n"))
	if got := reservationReply(t, secondReader); got != "busy" {
		t.Fatalf("second admission: %s", got)
	}
	if <-secondDone {
		t.Fatal("busy sandbox admitted a second session")
	}
	_ = first.Close()
	if <-firstDone {
		t.Fatal("disconnected reservation executed")
	}
	if len(slots) != 0 {
		t.Fatal("disconnected reservation leaked its slot")
	}
}

func TestInteractiveReservationExpiresAndNeverBypassesAttestation(t *testing.T) {
	for _, sendUnsignedStart := range []bool{false, true} {
		slots := make(chan struct{}, 1)
		client, reader, done := reservationPeer(t, slots, 100*time.Millisecond)
		_, _ = client.Write([]byte("{\"type\":\"reserve\"}\n"))
		if got := reservationReply(t, reader); got != "reserved" {
			t.Fatalf("admission: %s", got)
		}
		if sendUnsignedStart {
			_, _ = client.Write([]byte("{\"type\":\"start\",\"code\":\"class Main {}\"}\n"))
			if got := reservationReply(t, reader); got != "error" {
				t.Fatalf("unsigned source: %s", got)
			}
		}
		select {
		case accepted := <-done:
			if accepted {
				t.Fatal("unsigned or expired reservation executed")
			}
		case <-time.After(2 * time.Second):
			t.Fatal("reservation outlived its deadline")
		}
		if len(slots) != 0 {
			t.Fatal("rejected reservation leaked its slot")
		}
	}
}
