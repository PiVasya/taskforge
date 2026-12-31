package sqlworker

import (
	"context"
	"taskforge/sqlworker/internal/compute"
	"testing"
)

type deniedQueue struct {
	fakeQueue
	status int
	claims int
}

func (q *deniedQueue) Claim(context.Context, string, string, int, string) (*Job, error) {
	q.claims++
	return nil, &HTTPFailure{Status: q.status}
}

func TestRefusedWorkerDoesNotAckOrInterruptExistingSQLJobs(t *testing.T) {
	for _, status := range []int{409, 503} {
		q := &deniedQueue{status: status}
		w := &Worker{Client: q, slots: make(chan struct{}, 2), wake: make(chan struct{}, 1)}
		w.slots <- struct{}{}
		for range 2 {
			if w.delivery(context.Background(), "target", compute.Message{}) {
				t.Fatal("refusal must return the message")
			}
		}
		if q.claims != 1 || !w.suspended.Load() || len(w.wake) != 0 {
			t.Fatal("must stop claims, preserving active jobs")
		}
		w.releaseSlot()
		if len(w.wake) != 1 {
			t.Fatal("must stop subscriptions once idle")
		}
	}
}
