// Copyright 2026 Mofumofu
// SPDX-License-Identifier: Apache-2.0

package service

import (
	"context"
	"testing"
	"time"

	"github.com/redstore-noob/Mofumofu/agent-go/internal/protocol"
	"github.com/redstore-noob/Mofumofu/agent-go/internal/server"
)

func awaitEvent(t *testing.T, events <-chan protocol.ServerEvent, eventType string) protocol.ServerEvent {
	t.Helper()
	deadline := time.After(4 * time.Second)
	for {
		select {
		case event := <-events:
			if event.Type == eventType {
				return event
			}
		case <-deadline:
			t.Fatalf("timed out waiting for %s", eventType)
		}
	}
}

// A stop/restart issued through the Agent control API must not be persisted as a
// server.crashed event: Service.NoteIntentionalStop has to reach the event
// monitor, not only the supervisor.
func TestIntentionalStopSuppressesCrashEventAndClearRearms(t *testing.T) {
	application, fake, _ := newPhase4Service(t)
	fake.SetState(server.StateRunning)
	events := make(chan protocol.ServerEvent, 32)
	application.SetEventPublisher(func(event protocol.ServerEvent) { events <- event }, true)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	application.StartMonitor(ctx)
	// Give the monitor goroutine time to record its running baseline.
	time.Sleep(200 * time.Millisecond)

	application.NoteIntentionalStop()
	fake.SetState(server.StateStopped)
	changed := awaitEvent(t, events, protocol.EventTypeServerStateChanged)
	if changed.Details["previous"] != protocol.ServerStateRunning || changed.Details["current"] != protocol.ServerStateOffline {
		t.Fatalf("state change details=%v", changed.Details)
	}
	select {
	case event := <-events:
		t.Fatalf("intentional stop was reported as %s: %+v", event.Type, event)
	default:
	}

	// Re-arm as a restart/fresh start does, bring the server back up, then a
	// real crash must be reported again.
	application.ClearIntentionalStop()
	fake.SetState(server.StateStarting)
	awaitEvent(t, events, protocol.EventTypeServerStateChanged)
	fake.SetState(server.StateRunning)
	awaitEvent(t, events, protocol.EventTypeServerStateChanged)
	fake.SetState(server.StateCrashed)
	crash := awaitEvent(t, events, protocol.EventTypeServerCrashed)
	if crash.Message == "" {
		t.Fatalf("crash event missing message: %+v", crash)
	}
}
