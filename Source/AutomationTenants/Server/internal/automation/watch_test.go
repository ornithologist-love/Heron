package automation

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func mockWatch(t *testing.T, s *service, tenant, sensor string) Watch {
	t.Helper()
	watch, err := s.createWatch(Watch{
		TenantID: tenant, OwnerID: "mock-owner", Scope: "personal", SensorType: sensor,
		TargetSpec: map[string]any{"sample": "mock-target"}, TriggerKind: "terminal_batch",
		BatchMaxWaitSeconds: 60, TTLExpiresAt: time.Now().UTC().Add(time.Hour),
	})
	if err != nil {
		t.Fatal(err)
	}
	return watch
}

func postWatchEvent(t *testing.T, s *service, tenant string, event WatchEvent, wantStatus int) watchEventReceipt {
	t.Helper()
	body, err := json.Marshal(struct {
		TenantID string `json:"tenant_id,omitempty"`
		WatchEvent
	}{tenant, event})
	if err != nil {
		t.Fatal(err)
	}
	reply := httptest.NewRecorder()
	s.serve(reply, httptest.NewRequest(http.MethodPost, "/internal/watch/events", bytes.NewReader(body)))
	if reply.Code != wantStatus {
		t.Fatalf("post event %q: HTTP %d, want %d, body %s", event.EventID, reply.Code, wantStatus, reply.Body)
	}
	var receipt watchEventReceipt
	if wantStatus == http.StatusOK {
		if err := json.Unmarshal(reply.Body.Bytes(), &receipt); err != nil {
			t.Fatal(err)
		}
	}
	return receipt
}

func sensorWatchTargets(t *testing.T, s *service, path string) []watchTarget {
	t.Helper()
	reply := httptest.NewRecorder()
	s.serve(reply, httptest.NewRequest(http.MethodGet, "/internal/watch/sensors/"+path, nil))
	var result struct {
		Targets []watchTarget `json:"targets"`
	}
	if err := json.Unmarshal(reply.Body.Bytes(), &result); reply.Code != http.StatusOK || err != nil || result.Targets == nil {
		t.Fatalf("list targets: HTTP %d, body %s, error %v", reply.Code, reply.Body, err)
	}
	return result.Targets
}

func savedWatchBatch(t *testing.T, state tenantState, event WatchEvent) WatchBatch {
	t.Helper()
	for _, batch := range state.WatchBatches {
		if batch.WatchID == event.WatchID && batch.BatchKey == event.BatchKey {
			return batch
		}
	}
	t.Fatalf("batch %q was not saved", event.BatchKey)
	return WatchBatch{}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchRestoresStateAfterRestart(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	event := WatchEvent{EventID: "batch-start", WatchID: watch.ID, OccurredAt: time.Now().UTC(), EventKind: "batch_item",
		BatchKey: "sample-batch", BatchExpectedItems: 2, ItemKey: "first", ItemStatus: "running", Watermark: "cursor-1"}
	postWatchEvent(t, s, "", event, http.StatusOK)
	before := savedWatchBatch(t, readResourceState(t, s, watch.TenantID), event)

	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened

	restored, err := s.getWatch(watch.TenantID, watch.ID)
	if err != nil || restored.Watermark != event.Watermark || restored.Status != "active" ||
		restored.TargetSpec["sample"] != watch.TargetSpec["sample"] || !restored.TTLExpiresAt.Equal(watch.TTLExpiresAt) {
		t.Fatalf("restored watch = %+v, %v", restored, err)
	}
	retry := event
	retry.Watermark = "replayed-cursor"
	if receipt := postWatchEvent(t, s, watch.TenantID, retry, http.StatusOK); !receipt.Duplicate {
		t.Fatal("restarted store accepted an already recorded event")
	}
	state := s.store.states[watch.TenantID]
	batch := savedWatchBatch(t, *state, event)
	if state.SchemaVersion != 1 || state.Watches[watch.ID].Watermark != event.Watermark ||
		batch.ID != before.ID || !batch.DeadlineAt.Equal(before.DeadlineAt) || !batch.OpenedAt.Equal(before.OpenedAt) ||
		batch.CloseState != "open" || batch.ExpectedItems != event.BatchExpectedItems ||
		batch.Items[event.ItemKey].EventID != event.EventID || batch.Items[event.ItemKey].Status != event.ItemStatus {
		t.Fatalf("restored batch = %+v, watermark = %q, schema = %d",
			batch, state.Watches[watch.ID].Watermark, state.SchemaVersion)
	}
	event.EventID, event.ItemStatus = "first-finished", "succeeded"
	postWatchEvent(t, s, "", event, http.StatusOK)
	event.EventID, event.ItemKey = "second-finished", "second"
	postWatchEvent(t, s, "", event, http.StatusOK)
	saved := readResourceState(t, s, watch.TenantID)
	if batch = savedWatchBatch(t, saved, event); batch.CloseState != "closed_complete" || len(saved.WatchReports) != 1 {
		t.Fatalf("restored batch did not complete: %+v, reports = %+v", batch, saved.WatchReports)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchTimersExpireActiveTargetsAndRejectNewEvents(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	mockWatch(t, s, "meadow", "sample")
	mockWatch(t, s, "orchard", "other-sensor")
	if targets := sensorWatchTargets(t, s, "sample/targets"); len(targets) != 2 {
		t.Fatalf("cross-tenant targets = %+v", targets)
	}
	if targets := sensorWatchTargets(t, s, "sample/targets?tenant_id=orchard"); len(targets) != 1 ||
		targets[0].WatchID != watch.ID || targets[0].TenantID != watch.TenantID ||
		targets[0].TargetSpec["sample"] != watch.TargetSpec["sample"] || targets[0].BatchMaxWaitSeconds != watch.BatchMaxWaitSeconds {
		t.Fatalf("filtered sensor targets = %+v", targets)
	}

	s.advanceWatchTimers(watch.TTLExpiresAt)
	if status := readResourceState(t, s, watch.TenantID).Watches[watch.ID].Status; status != "expired" {
		t.Fatalf("timer at TTL left watch %q", status)
	}
	if targets := sensorWatchTargets(t, s, "sample/targets?tenant_id=orchard"); len(targets) != 0 {
		t.Fatalf("targets after TTL = %+v", targets)
	}
	postWatchEvent(t, s, "", WatchEvent{
		EventID: "after-ttl", WatchID: watch.ID, OccurredAt: watch.TTLExpiresAt, EventKind: "state_changed",
	}, http.StatusConflict)
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchLifecycleControlsSensorVisibility(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	paused, err := s.pauseWatch(watch.TenantID, watch.ID)
	if err != nil || paused.Status != "paused" {
		t.Fatalf("paused watch = %+v, %v", paused, err)
	}
	if targets := sensorWatchTargets(t, s, "sample/targets"); len(targets) != 0 {
		t.Fatalf("paused watch was exposed: %+v", targets)
	}
	active, err := s.resumeWatch(watch.TenantID, watch.ID)
	if err != nil || active.Status != "active" || !active.TTLExpiresAt.Equal(watch.TTLExpiresAt) {
		t.Fatalf("resumed watch = %+v, %v", active, err)
	}
	stopped, err := s.stopWatch(watch.TenantID, watch.ID)
	if err != nil || stopped.Status != "stopped" {
		t.Fatalf("stopped watch = %+v, %v", stopped, err)
	}
	if _, err := s.resumeWatch(watch.TenantID, watch.ID); err == nil {
		t.Fatal("stopped watch was reactivated")
	}
	listed, err := s.listWatches(watch.TenantID)
	if err != nil || len(listed) != 1 || listed[0].ID != watch.ID || listed[0].Status != "stopped" {
		t.Fatalf("listed watches = %+v, %v", listed, err)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchEventReplayHasNoSideEffects(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	evidence := WatchEvidenceRef{Kind: "artifact", Ref: "sample-ref"}
	event := WatchEvent{EventID: "change", WatchID: watch.ID, OccurredAt: time.Now().UTC(), EventKind: "state_changed",
		Watermark: "cursor-1", Facts: map[string]any{"sample": "fact"}, EvidenceRefs: []WatchEvidenceRef{evidence}}
	invalid := event
	invalid.OccurredAt = time.Time{}
	postWatchEvent(t, s, "", invalid, http.StatusBadRequest)
	postWatchEvent(t, s, "meadow", event, http.StatusNotFound)
	if receipt := postWatchEvent(t, s, watch.TenantID, event, http.StatusOK); receipt.Duplicate {
		t.Fatal("first event reported as duplicate")
	}
	retry := event
	retry.Watermark = "replayed-cursor"
	if receipt := postWatchEvent(t, s, "", retry, http.StatusOK); !receipt.Duplicate {
		t.Fatal("repeated event was accepted")
	}
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchReports) != 1 || state.Watches[watch.ID].Watermark != event.Watermark {
		t.Fatalf("replay changed persisted reports or watermark: %+v", state)
	}
	for _, report := range state.WatchReports {
		if report.EventID != event.EventID || report.WatchID != watch.ID || report.Kind != "event" ||
			report.FactsSnapshot["sample"] != event.Facts["sample"] || len(report.EvidenceRefs) != 1 || report.EvidenceRefs[0] != evidence {
			t.Fatalf("event report = %+v", report)
		}
	}
	if targets := sensorWatchTargets(t, s, "sample/targets"); len(targets) != 1 || targets[0].Watermark != event.Watermark {
		t.Fatalf("sensor did not receive accepted watermark: %+v", targets)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchKeepsRecentEventIDsWithinBound(t *testing.T) {
	var state tenantState
	now := time.Now().UTC()
	state.rememberWatchEvent("oldest", now.Add(-time.Minute))
	for i := 1; i < watchSeenEventLimit; i++ {
		state.rememberWatchEvent(fmt.Sprintf("event-%d", i), now)
	}
	state.rememberWatchEvent("newest", now)
	if len(state.WatchSeenEvents) != watchSeenEventLimit || !state.WatchSeenEvents["oldest"].IsZero() ||
		!state.WatchSeenEvents["newest"].Equal(now) {
		t.Fatal("the oldest event ID should make room for the latest event ID")
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchBatchCompletesWithExpectedItemsOrCloseSignal(t *testing.T) {
	for _, scenario := range []struct {
		name          string
		expectedItems int
		explicitClose bool
	}{
		{"expected items", 2, false},
		{"explicit close", 0, true},
	} {
		t.Run(scenario.name, func(t *testing.T) {
			s := mockService(t)
			watch := mockWatch(t, s, "orchard", "sample")
			first := WatchEvent{EventID: "first-finished", WatchID: watch.ID, OccurredAt: time.Now().UTC(),
				EventKind: "batch_item", BatchKey: "sample-batch", BatchExpectedItems: scenario.expectedItems,
				ItemKey: "first", ItemStatus: "succeeded"}
			postWatchEvent(t, s, "", first, http.StatusOK)
			second := first
			second.EventID, second.ItemKey, second.ItemStatus = "second-running", "second", "running"
			postWatchEvent(t, s, "", second, http.StatusOK)
			if scenario.explicitClose {
				postWatchEvent(t, s, "", WatchEvent{EventID: "close-signal", WatchID: watch.ID, OccurredAt: first.OccurredAt,
					EventKind: "batch_closed", BatchKey: first.BatchKey}, http.StatusOK)
			}
			state := readResourceState(t, s, watch.TenantID)
			if batch := savedWatchBatch(t, state, first); batch.CloseState != "open" || len(state.WatchReports) != 0 {
				t.Fatalf("batch closed with a running member: %+v", batch)
			}
			second.EventID, second.ItemStatus = "second-finished", "failed"
			postWatchEvent(t, s, "", second, http.StatusOK)
			state = readResourceState(t, s, watch.TenantID)
			batch := savedWatchBatch(t, state, first)
			if batch.CloseState != "closed_complete" || batch.ClosedAt == nil || len(state.WatchReports) != 1 {
				t.Fatalf("completed batch = %+v, reports = %+v", batch, state.WatchReports)
			}
			for _, report := range state.WatchReports {
				if report.Kind != "complete" || report.BatchID != batch.ID || report.EventID != second.EventID {
					t.Fatalf("complete report = %+v", report)
				}
			}
		})
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchBatchTimeoutSnapshotsAndReportsLateTerminalItems(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	first := WatchEvent{EventID: "first-finished", WatchID: watch.ID, OccurredAt: time.Now().UTC(),
		EventKind: "batch_item", BatchKey: "sample-batch", BatchExpectedItems: 3, ItemKey: "first", ItemStatus: "succeeded"}
	postWatchEvent(t, s, "", first, http.StatusOK)
	late := first
	late.EventID, late.ItemKey, late.ItemStatus = "second-running", "second", "running"
	postWatchEvent(t, s, "", late, http.StatusOK)
	state := readResourceState(t, s, watch.TenantID)
	batch := savedWatchBatch(t, state, first)
	// Put the persisted window in the past so event ingestion must advance the timeout itself.
	if err := s.store.change(watch.TenantID, func(state *tenantState) error {
		batch.OpenedAt = first.OccurredAt.Add(-2 * time.Minute)
		batch.DeadlineAt = batch.OpenedAt.Add(time.Duration(watch.BatchMaxWaitSeconds) * time.Second)
		state.WatchBatches[batch.ID] = batch
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	late.EventID, late.ItemStatus = "second-finished", "failed"
	postWatchEvent(t, s, "", late, http.StatusOK)
	state = readResourceState(t, s, watch.TenantID)
	if partial := savedWatchBatch(t, state, first); partial.CloseState != "closed_partial_timeout" || len(partial.Items) != 2 {
		t.Fatalf("partially closed batch = %+v", partial)
	}
	late.EventID = "second-finished-again"
	postWatchEvent(t, s, "", late, http.StatusOK)
	late.EventID, late.ItemKey, late.ItemStatus = "third-finished", "third", "aborted"
	postWatchEvent(t, s, "", late, http.StatusOK)
	s.advanceWatchTimers(time.Now().Add(time.Minute))

	state = readResourceState(t, s, watch.TenantID)
	batch = savedWatchBatch(t, state, first)
	if batch.CloseState != "closed_complete" || len(batch.Items) != 3 || len(state.WatchReports) != 3 {
		t.Fatalf("batch after late arrivals = %+v, reports = %+v", batch, state.WatchReports)
	}
	reportItems := map[string]int{"": 2, "second-finished": 2, "third-finished": 3}
	for _, report := range state.WatchReports {
		wantItems, known := reportItems[report.EventID]
		items, ok := report.FactsSnapshot["items"].(map[string]any)
		wantKind := "incremental"
		if report.EventID == "" {
			wantKind = "partial_timeout"
		}
		if !known || !ok || len(items) != wantItems || report.Kind != wantKind || report.BatchID != batch.ID {
			t.Fatalf("timeout or late-arrival report = %+v", report)
		}
		if report.Kind == "partial_timeout" {
			second, ok := items["second"].(map[string]any)
			if !ok || second["status"] != "running" {
				t.Fatalf("partial report changed after the second item finished: %+v", report.FactsSnapshot)
			}
		}
		delete(reportItems, report.EventID)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchBatchAbortEndsAggregation(t *testing.T) {
	s := mockService(t)
	watch := mockWatch(t, s, "orchard", "sample")
	item := WatchEvent{EventID: "item-running", WatchID: watch.ID, OccurredAt: time.Now().UTC(),
		EventKind: "batch_item", BatchKey: "sample-batch", BatchExpectedItems: 1, ItemKey: "sample", ItemStatus: "running"}
	postWatchEvent(t, s, "", item, http.StatusOK)
	abort := WatchEvent{EventID: "cancelled", WatchID: watch.ID, OccurredAt: item.OccurredAt,
		EventKind: "batch_closed", BatchKey: item.BatchKey, Aborted: true}
	postWatchEvent(t, s, "", abort, http.StatusOK)
	item.EventID, item.ItemStatus = "item-finished", "failed"
	postWatchEvent(t, s, "", item, http.StatusOK)
	s.advanceWatchTimers(time.Now().Add(time.Minute))

	state := readResourceState(t, s, watch.TenantID)
	batch := savedWatchBatch(t, state, abort)
	if batch.CloseState != "closed_aborted" || batch.ClosedAt == nil || len(state.WatchReports) != 1 {
		t.Fatalf("aborted batch = %+v, reports = %+v", batch, state.WatchReports)
	}
	for _, report := range state.WatchReports {
		if report.Kind != "aborted" || report.EventID != abort.EventID || report.BatchID != batch.ID {
			t.Fatalf("cancellation report = %+v", report)
		}
	}
}
