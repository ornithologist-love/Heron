package automation

import (
	"testing"
)

// Anchor: Docs/automation-tenants-server.md#webhook-identity
func TestRunReportPersistsPendingWebhookWithTheRunTransition(t *testing.T) {
	s := mockService(t)
	const tenant = "orchard"
	id := seedRun(t, s, tenant)
	hook := eventHookConfig{Name: "mock-receiver", URL: "http://127.0.0.1:9/events", Secret: "mock-webhook-secret-for-testing-only"}
	for i := range s.config.Tenants {
		if s.config.Tenants[i].ID == tenant {
			s.config.Tenants[i].EventHooks = []eventHookConfig{hook}
		}
	}
	reopen := func() {
		t.Helper()
		if err := s.store.lock.Close(); err != nil {
			t.Fatal(err)
		}
		recovered, err := openStore(s.config)
		if err != nil {
			t.Fatal(err)
		}
		s.store = recovered
	}
	// The HTTP handler runs without the event dispatcher, leaving the hook pending.
	reopen()
	before := s.store.states[tenant].Runs[id]
	reported := postAgentRunReport(t, s, id, ReportRequest{MachineName: before.MachineName, State: "failed", Detail: "mock failure"})
	reopen()

	recovered := s.store.states[tenant]
	run := recovered.Runs[id]
	if run.ID != reported.ID || run.State != "failed" || run.State != reported.State ||
		run.Revision != reported.Revision || run.Revision <= before.Revision || run.Detail != reported.Detail {
		t.Fatalf("recovered run = %+v, want the reported transition %+v", run, reported)
	}
	if len(recovered.Outbox) != 1 {
		t.Fatalf("recovered outbox has %d entries, want one pending transition", len(recovered.Outbox))
	}
	entry := recovered.Outbox[0]
	event := entry.Event
	if entry.Hook != hook.Name || entry.Attempts != 0 || entry.NextAttemptAt.IsZero() ||
		event.ID == "" || event.Type != "run.state_changed" || event.TenantID != tenant || event.OccurredAt.IsZero() ||
		event.PreviousState != before.State || event.State != run.State || event.Run.ID != run.ID ||
		event.Run.Revision != run.Revision || event.Run.TaskID != run.TaskID || event.Run.MachineName != run.MachineName ||
		event.Run.Detail != run.Detail {
		t.Fatalf("recovered outbox entry does not describe the committed transition: %+v", entry)
	}
}
