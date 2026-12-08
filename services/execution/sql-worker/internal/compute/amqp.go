// Package compute implements durable RabbitMQ push delivery using the official
// AMQP client. It never requests work from an idle Execution API.
package compute

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"net/url"
	"strings"
	"sync"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

const Prefix = "taskforge.compute.sql.v1."
const DeadQueue = "taskforge.compute.dead.v1"

type Config struct{ Host, Port, VHost, User, Password string }
type Message struct {
	JobID      string `json:"jobId"`
	Generation int    `json:"generation"`
}

func Connect(c Config) (*amqp.Connection, error) {
	if c.User == "" || c.Password == "" {
		return nil, errors.New("RabbitMQ credentials required")
	}
	for _, host := range strings.Split(c.Host, ",") {
		host = strings.TrimSpace(host)
		if host == "" {
			continue
		}
		u := url.URL{Scheme: "amqp", Host: net.JoinHostPort(host, c.Port), User: url.UserPassword(c.User, c.Password), Path: "/" + c.VHost, RawPath: "/" + url.PathEscape(c.VHost)}
		conn, err := amqp.DialConfig(u.String(), amqp.Config{Heartbeat: 15 * time.Second, Dial: amqp.DefaultDial(5 * time.Second)})
		if err == nil {
			return conn, nil
		}
	}
	return nil, errors.New("RabbitMQ connection unavailable")
}

// One connection per SQL container; channel per immutable runtime profile.
// Prefetch is per profile (quorum queues do not support global QoS). The caller
// enforces the shared process-wide concurrency budget across all profiles.
func Consume(ctx context.Context, conn *amqp.Connection, target string, concurrency int, handle func(context.Context, string, Message) bool, ready func()) error {
	ch, err := conn.Channel()
	if err != nil {
		return err
	}
	defer ch.Close()
	if _, err = ch.QueueDeclare(DeadQueue, true, false, false, false, amqp.Table{"x-queue-type": "quorum", "x-message-ttl": int32(86400000)}); err != nil {
		return err
	}
	q, err := ch.QueueDeclare(Prefix+target, true, false, false, false, amqp.Table{"x-queue-type": "quorum", "x-dead-letter-exchange": "", "x-dead-letter-routing-key": DeadQueue, "x-delivery-limit": int32(20)})
	if err != nil {
		return err
	}
	if err = ch.Qos(concurrency, 0, false); err != nil {
		return err
	}
	if err = ctx.Err(); err != nil {
		return err
	}
	// Channel.Close owns cancellation and requeues unacknowledged deliveries.
	// ConsumeWithContext starts a concurrent Cancel RPC, which can race Close
	// on the same AMQP channel and leave one RPC waiting for the wrong reply.
	deliveries, err := ch.Consume(q.Name, "", false, false, false, false, nil)
	if err != nil {
		return err
	}
	ready()
	var wg sync.WaitGroup
	session, cancel := context.WithCancel(ctx)
	defer func() { cancel(); wg.Wait() }()
	failure := make(chan error, 1)
	for i := 0; i < concurrency; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			for {
				select {
				case <-session.Done():
					return
				case d, ok := <-deliveries:
					if !ok {
						select {
						case failure <- errors.New("RabbitMQ consumer closed"):
						default:
						}
						return
					}
					var msg Message
					if len(d.Body) > 1024 || json.Unmarshal(d.Body, &msg) != nil || msg.JobID == "" || msg.Generation < 0 {
						if e := d.Reject(false); e != nil {
							select {
							case failure <- e:
							default:
							}
							return
						}
						continue
					}
					done := handle(session, target, msg)
					if session.Err() != nil {
						return
					}
					var e error
					if done {
						e = d.Ack(false)
					} else {
						// A failed delivery is retried, not a spin on the API. RabbitMQ
						// bounds poison deliveries and preserves them in the DLQ.
						timer := time.NewTimer(2 * time.Second)
						select {
						case <-session.Done():
							timer.Stop()
							return
						case <-timer.C:
						}
						e = d.Reject(true)
					}
					if e != nil {
						select {
						case failure <- e:
						default:
						}
						return
					}
				}
			}
		}()
	}
	select {
	case <-ctx.Done():
		return ctx.Err()
	case e := <-failure:
		return fmt.Errorf("consume failed: %w", e)
	}
}
