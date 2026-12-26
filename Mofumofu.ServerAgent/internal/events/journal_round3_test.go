// Copyright 2026 Mofumofu
// SPDX-License-Identifier: Apache-2.0

package events

import (
	"context"
	"errors"
	"path/filepath"
	"testing"
	"time"

	"github.com/redstore-noob/Mofumofu/agent-go/internal/protocol"
)

func TestJournalOpenAfterCloseReturnsErrClosed(t *testing.T) {
	journal, err := OpenJournal(filepath.Join(t.TempDir(), "events.jsonl"), 16, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	if err := journal.Close(context.Background()); err != nil {
		t.Fatal(err)
	}
	subscription, err := journal.Open(context.Background(), nil, func(cursor string) protocol.SnapshotFrame {
		frame := protocol.NewSnapshotFrame()
		frame.Cursor = cursor
		return frame
	})
	if !errors.Is(err, ErrClosed) {
		if subscription != nil {
			subscription.Close()
		}
		t.Fatalf("Open() after Close error = %v, want ErrClosed", err)
	}
	if subscription != nil {
		t.Fatal("Open() after Close returned a subscription")
	}
}

func TestJournalCloseClosesExistingSubscriptions(t *testing.T) {
	journal, err := OpenJournal(filepath.Join(t.TempDir(), "events.jsonl"), 16, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	subscription, err := journal.Open(context.Background(), nil, func(cursor string) protocol.SnapshotFrame {
		frame := protocol.NewSnapshotFrame()
		frame.Cursor = cursor
		return frame
	})
	if err != nil {
		t.Fatal(err)
	}
	if err := journal.Close(context.Background()); err != nil {
		t.Fatal(err)
	}
	for range subscription.Frames {
		t.Fatal("subscription received a frame after journal close")
	}
}

func TestJournalCloseDrainsAcceptedRequests(t *testing.T) {
	journal, err := OpenJournal(filepath.Join(t.TempDir(), "events.jsonl"), 64, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	const total = 25
	// Hold the journal lock so the drain loop cannot pop while every request
	// is being accepted; this makes "accepted before Close" deterministic.
	journal.mu.Lock()
	results := make(chan error, total)
	for index := 0; index < total; index++ {
		event := protocol.NewServerEvent()
		event.EventID = "evt-drain-" + string(rune('a'+index))
		event.Type = protocol.EventTypeServerStateChanged
		go func(event protocol.ServerEvent) {
			results <- journal.AppendEvent(context.Background(), event)
		}(event)
	}
	deadline := time.Now().Add(5 * time.Second)
	for {
		journal.queueMu.Lock()
		queued := len(journal.queue)
		journal.queueMu.Unlock()
		// One request may already be popped and blocked inside append().
		if queued >= total-1 {
			break
		}
		if time.Now().After(deadline) {
			journal.mu.Unlock()
			t.Fatalf("only %d requests were queued", queued)
		}
		time.Sleep(time.Millisecond)
	}
	closeResult := make(chan error, 1)
	go func() { closeResult <- journal.Close(context.Background()) }()
	journal.mu.Unlock()
	for index := 0; index < total; index++ {
		select {
		case err := <-results:
			if err != nil {
				t.Fatalf("accepted AppendEvent() error = %v", err)
			}
		case <-time.After(5 * time.Second):
			t.Fatalf("only %d/%d accepted appends completed", index, total)
		}
	}
	select {
	case err := <-closeResult:
		if err != nil {
			t.Fatalf("Close() error = %v", err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("Close() did not return")
	}
}
