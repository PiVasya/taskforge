package compute

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"testing"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

// Real broker: two competing subscribers to the SAME quorum queue. Destroy
// the first connection before ACK; the other subscriber receives the job.
func TestRealRabbitDelivery(t *testing.T) {
	if os.Getenv("SQL_TEST_ENGINE_GATE") != "1" {
		t.Skip("requires disposable RabbitMQ gate")
	}
	cfg := Config{Host: os.Getenv("SQL_TEST_RABBIT_HOST"), Port: os.Getenv("SQL_TEST_RABBIT_AMQP_PORT"), VHost: "/", User: "taskforge", Password: os.Getenv("SQL_TEST_PASSWORD")}
	if cfg.Host == "" || cfg.Password == "" {
		t.Fatal("missing disposable broker configuration")
	}
	if cfg.Port == "" {
		cfg.Port = "5672"
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	target := fmt.Sprintf("%x", sha256.Sum256([]byte(time.Now().String())))
	first, err := Connect(cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer first.Close()
	second, err := Connect(cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer second.Close()
	publish, err := Connect(cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer publish.Close()
	ch, err := publish.Channel()
	if err != nil {
		t.Fatal(err)
	}
	defer ch.Close()
	firstCtx, stopFirst := context.WithCancel(ctx)
	defer stopFirst()
	firstReady := make(chan struct{})
	firstDelivery := make(chan Message, 1)
	firstDone := make(chan error, 1)
	go func() {
		firstDone <- Consume(firstCtx, first, target, 1, func(c context.Context, _ string, m Message) bool { firstDelivery <- m; <-c.Done(); return false }, func() { close(firstReady) })
	}()
	select {
	case <-firstReady:
	case e := <-firstDone:
		t.Fatal(e)
	case <-ctx.Done():
		t.Fatal("first subscription not ready")
	}
	body, _ := json.Marshal(Message{JobID: "10000000-0000-4000-8000-000000000001", Generation: 0})
	if err = ch.Confirm(false); err != nil {
		t.Fatal(err)
	}
	confirms := ch.NotifyPublish(make(chan amqp.Confirmation, 1))
	if err = ch.PublishWithContext(ctx, "", Prefix+target, true, false, amqp.Publishing{DeliveryMode: amqp.Persistent, Body: body}); err != nil {
		t.Fatal(err)
	}
	select {
	case c := <-confirms:
		if !c.Ack {
			t.Fatal("publication not confirmed")
		}
	case <-ctx.Done():
		t.Fatal("confirm timeout")
	}
	var expected Message
	select {
	case expected = <-firstDelivery:
	case <-ctx.Done():
		t.Fatal("no first delivery")
	}
	secondReady := make(chan struct{})
	secondDelivery := make(chan Message, 1)
	secondDone := make(chan error, 1)
	go func() {
		secondDone <- Consume(ctx, second, target, 1, func(_ context.Context, _ string, m Message) bool { secondDelivery <- m; return true }, func() { close(secondReady) })
	}()
	select {
	case <-secondReady:
	case e := <-secondDone:
		t.Fatal(e)
	case <-ctx.Done():
		t.Fatal("second subscription not ready")
	}
	select {
	case <-secondDelivery:
		t.Fatal("unacked job delivered concurrently")
	case <-time.After(300 * time.Millisecond):
	}
	stopFirst()
	_ = first.Close()
	select {
	case <-firstDone:
	case <-ctx.Done():
		t.Fatal("first consumer did not stop")
	}
	select {
	case got := <-secondDelivery:
		if got != expected {
			t.Fatal("different job delivered")
		}
	case <-ctx.Done():
		t.Fatal("unacknowledged job not redelivered")
	}
	cancel()
	select {
	case <-secondDone:
	case <-time.After(5 * time.Second):
		t.Fatal("second consumer did not stop")
	}
}
