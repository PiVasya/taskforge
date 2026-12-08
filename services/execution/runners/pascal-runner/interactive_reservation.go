package main

import (
	"bufio"
	"encoding/json"
	"log"
	"net"
	"time"
)

// A reservation owns the same single slot as HTTP/batch/image execution. The
// API keeps this TCP connection pinned to one sandbox; DNS is used only when
// opening a session. A lost connection before start automatically frees it.
func reserveInteractiveStart(kind string, conn net.Conn, slots chan struct{}, timeout time.Duration) (*bufio.Reader, *interactiveMessage, bool) {
	reader := bufio.NewReaderSize(conn, 64*1024)
	writer := &interactiveWriter{enc: json.NewEncoder(conn), conn: conn}
	_ = conn.SetReadDeadline(time.Now().Add(timeout))
	owned, accepted := false, false
	defer func() {
		if owned && !accepted {
			<-slots
		}
	}()
	readMessage := func() (*interactiveMessage, bool) {
		line, err := readInteractiveLine(reader, interactiveMaxStartMessage)
		if err != nil {
			return nil, false
		}
		var message interactiveMessage
		if json.Unmarshal(line, &message) != nil {
			return nil, false
		}
		return &message, true
	}
	enter := func() bool {
		select {
		case slots <- struct{}{}:
			owned = true
			return true
		default:
			_ = writer.send(map[string]any{"type": "busy", "code": "RUNNER_BUSY", "message": "Песочница занята."})
			return false
		}
	}
	start, ok := readMessage()
	if !ok {
		return nil, nil, false
	}
	if start.Type == "reserve" {
		if !enter() {
			return nil, nil, false
		}
		if writer.send(map[string]any{"type": "reserved"}) != nil {
			return nil, nil, false
		}
		start, ok = readMessage()
		if !ok {
			return nil, nil, false
		}
	}
	if start.Type != "start" {
		return nil, nil, false
	}
	if err := validateRunRequest(start.Code, nil); err != nil {
		_ = writer.send(map[string]any{"type": "error", "message": err.Error()})
		return nil, nil, false
	}
	// Reservation never authorizes execution: exact-source attestation remains
	// mandatory for both the reserved and legacy direct-start protocol.
	if err := verifyPolicyAttestation(kind, "standard", start.Code, start.Attestation); err != nil {
		log.Printf("%s-runner rejected interactive unattested source: %T", kind, err)
		_ = writer.send(map[string]any{"type": "error", "message": "Код не прошёл обязательную проверку безопасности."})
		return nil, nil, false
	}
	if !owned && !enter() {
		return nil, nil, false
	}
	_ = conn.SetReadDeadline(time.Time{})
	accepted = true
	return reader, start, true
}
