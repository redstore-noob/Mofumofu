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
	path := filepath.Join(t.TempDir(), "events.jsonl")
	journal, err := OpenJournal(path, 16, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	defer journal.Close(ctx)

	// Keep the drain worker from writing to disk while Close seals the queue.
	journal.mu.Lock()
	func() {
		defer journal.mu.Unlock()
		for _, line := range []string{"first", "second"} {
			if err := journal.EnqueueConsole(line); err != nil {
				t.Fatal(err)
			}
		}
		closeCtx, cancelClose := context.WithCancel(ctx)
		cancelClose()
		if err := journal.Close(closeCtx); !errors.Is(err, context.Canceled) {
			t.Fatalf("Close while writes are pending: %v", err)
		}
		if err := journal.EnqueueConsole("after close"); !errors.Is(err, ErrClosed) {
			t.Fatalf("enqueue after close: %v", err)
		}
	}()

	if err := journal.Close(ctx); err != nil {
		t.Fatal(err)
	}
	reopened, err := OpenJournal(path, 16, nil, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer reopened.Close(ctx)
	entries, cursor, err := reopened.ConsoleAfter(ctx, 0, 10)
	if err != nil || len(entries) != 2 || entries[0].Message != "first" || entries[1].Message != "second" {
		t.Fatalf("reopened entries = %v, cursor = %q, error = %v", entries, cursor, err)
	}
}
