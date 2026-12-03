package automation

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"slices"
	"testing"
	"time"
)

func createTriggerWatch(t *testing.T, s *service, kind string, rule WatchTriggerRule) Watch {
	t.Helper()
	watch, err := s.createWatch(Watch{
		TenantID: "orchard", OwnerID: "mock-owner", Scope: "personal", SensorType: "sample",
		TargetSpec: map[string]any{}, TriggerKind: kind, TriggerRule: &rule,
		TTLExpiresAt: time.Now().UTC().Add(time.Hour),
	})
	if err != nil {
		t.Fatal(err)
	}
	return watch
}

func sampleWatchEvent(watch Watch, id string, facts map[string]any) WatchEvent {
	return WatchEvent{WatchID: watch.ID, EventID: id, OccurredAt: time.Now().UTC(), EventKind: "state_changed", Facts: facts}
}

func requireWatchTriggerAudit(t *testing.T, state tenantState, eventID, detail string) WatchAuditEntry {
	t.Helper()
	for _, audit := range state.WatchAudit {
		if audit.EventID == eventID && audit.Stage == "policy_suppressed" && audit.Detail == detail && audit.ReportID == "" {
			return audit
		}
	}
	t.Fatalf("event %q is missing suppression audit %q", eventID, detail)
	return WatchAuditEntry{}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchStateTransitionKeepsPerTargetBaselineAcrossRestart(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	watch := createTriggerWatch(t, s, "state_transition", WatchTriggerRule{FromStates: []string{"idle"}, ToStates: []string{"ready"}})

	for _, sample := range []struct {
		id, target, state, suppression string
		reports                        int
	}{
		{"initial", "target-a", "idle", "initial_snapshot", 0},
		{"steady", "target-a", "idle", "steady_state_unchanged", 0},
		{"wrong-to", "target-a", "blocked", "state_filter_mismatch", 0},
		{"wrong-from", "target-a", "ready", "state_filter_mismatch", 0},
		{"reset", "target-a", "idle", "state_filter_mismatch", 0},
		{"change", "target-a", "ready", "", 1},
		{"other-target", "target-b", "ready", "initial_snapshot", 1},
		{"after-restart", "target-a", "ready", "steady_state_unchanged", 1},
	} {
		if sample.id == "after-restart" {
			reopenWatchStore(t, s)
		}
		event := sampleWatchEvent(watch, sample.id, map[string]any{"target_key": sample.target, "state": sample.state})
		postWatchEvent(t, s, watch.TenantID, event, http.StatusOK)
		state := readResourceState(t, s, watch.TenantID)
		if state.SchemaVersion != 1 || len(state.WatchReports) != sample.reports || len(state.WatchOutbox) != sample.reports {
			t.Fatalf("%s: schema=%d, reports=%d, wakeups=%d, want %d reports and wakeups", sample.id,
				state.SchemaVersion, len(state.WatchReports), len(state.WatchOutbox), sample.reports)
		}
		snapshot := state.WatchSnapshots[watch.ID+":"+sample.target]
		if !snapshot.HasState || snapshot.State != sample.state || snapshot.UpdatedAt.IsZero() {
			t.Fatalf("%s: saved snapshot = %+v", sample.id, snapshot)
		}
		if sample.suppression != "" {
			audit := requireWatchTriggerAudit(t, state, sample.id, sample.suppression)
			if !snapshot.UpdatedAt.Equal(audit.OccurredAt) {
				t.Fatalf("%s: snapshot timestamp did not advance with the sample", sample.id)
			}
			continue
		}
		entry := state.WatchOutbox[0]
		report := state.WatchReports[entry.ReportID]
		want := WatchTransitionDiff{PreviousState: "idle", CurrentState: sample.state}
		if report.EventID != sample.id || report.Kind != "transition" || report.TransitionDiff == nil || *report.TransitionDiff != want ||
			entry.TransitionDiff == nil || *entry.TransitionDiff != want {
			t.Fatalf("transition report = %+v, report diff = %+v, wakeup diff = %+v", report, report.TransitionDiff, entry.TransitionDiff)
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchThresholdTriggersOnlyOnEntry(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	limit := 10.0
	watch := createTriggerWatch(t, s, "threshold", WatchTriggerRule{Operator: "lt", ThresholdValue: &limit})
	for _, sample := range []struct {
		id, suppression string
		value, previous float64
		reports         int
	}{
		{"initial", "initial_snapshot", 12, 0, 0},
		{"cross", "", 0, 12, 1},
		{"still-met", "threshold_already_met", 8, 0, 1},
		{"recovered", "threshold_not_met", 10, 0, 1},
		{"cross-again", "", 7.5, 10, 2},
		{"after-rule-update", "threshold_already_met", 8, 0, 2},
	} {
		if sample.id == "still-met" {
			reopenWatchStore(t, s)
		}
		if sample.id == "after-rule-update" {
			// Changing to an unmet rule and back must reclassify the last value without reporting either edit.
			for _, newLimit := range []float64{5, limit} {
				if _, err := s.updateWatch(watch.TenantID, watch.ID, mcpWatchUpdateInput{
					TriggerRule: &WatchTriggerRule{Operator: "lt", ThresholdValue: &newLimit},
				}); err != nil {
					t.Fatal(err)
				}
				snapshot := readResourceState(t, s, watch.TenantID).WatchSnapshots[watch.ID]
				if snapshot.ThresholdMet != (snapshot.Value < newLimit) {
					t.Fatalf("snapshot was not reclassified against threshold %v: %+v", newLimit, snapshot)
				}
			}
		}
		event := sampleWatchEvent(watch, sample.id, map[string]any{"value": sample.value})
		if sample.id == "initial" {
			event.Facts["value"] = int(sample.value)
			if _, err := s.ingestWatchEvent(watch.TenantID, event); err != nil {
				t.Fatal(err)
			}
		} else {
			postWatchEvent(t, s, watch.TenantID, event, http.StatusOK)
		}
		state := readResourceState(t, s, watch.TenantID)
		snapshot := state.WatchSnapshots[watch.ID]
		if !snapshot.HasValue || snapshot.Value != sample.value || snapshot.ThresholdMet != (sample.value < limit) {
			t.Fatalf("%s: saved snapshot = %+v", sample.id, snapshot)
		}
		if len(state.WatchReports) != sample.reports || len(state.WatchOutbox) != sample.reports {
			t.Fatalf("%s: reports=%d, wakeups=%d, want %d each", sample.id, len(state.WatchReports), len(state.WatchOutbox), sample.reports)
		}
		if sample.suppression != "" {
			requireWatchTriggerAudit(t, state, sample.id, sample.suppression)
			continue
		}
		entry := state.WatchOutbox[sample.reports-1]
		report := state.WatchReports[entry.ReportID]
		if report.EventID != sample.id || report.Kind != "threshold" || entry.Kind != "threshold" {
			t.Fatalf("%s: report = %+v, wakeup kind = %s", sample.id, report, entry.Kind)
		}
		for _, diff := range []*WatchTransitionDiff{report.TransitionDiff, entry.TransitionDiff} {
			if diff == nil || diff.PreviousValue == nil || *diff.PreviousValue != sample.previous ||
				diff.CurrentValue == nil || *diff.CurrentValue != sample.value || diff.ThresholdMet == nil || !*diff.ThresholdMet {
				t.Fatalf("%s: threshold diff = %+v", sample.id, diff)
			}
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchSharedHubRouteAndTriggerRuleOverMCP(t *testing.T) {
	received := make(chan watchWakeup, 1)
	receiver := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var payload watchWakeup
		if err := json.NewDecoder(r.Body).Decode(&payload); err != nil {
			t.Error(err)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		received <- payload
		w.WriteHeader(http.StatusNoContent)
	}))
	t.Cleanup(receiver.Close)
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", receiver.URL))
	s.config.MCP = &mcpConfig{TenantIDs: []string{"orchard"}, BearerToken: mockWatchMCPToken}
	server := httptest.NewServer(s.automationMCP())
	t.Cleanup(server.Close)
	client := connectWatchMCP(t, server.URL+"/automation", mockWatchMCPToken)

	const actor, cardTag = "mock-owner", "mock-card"
	route := map[string]string{
		"channel_type": "mock-channel", "bot_role": "mock-role", "target_chat_ref": "mock-chat",
		"entry_mode": "invalid", "card_tag": cardTag,
	}
	create := map[string]any{
		"actor_id": actor, "scope": "personal", "sensor_type": "sample", "trigger_kind": "state_transition",
		"target_spec": map[string]any{"sample": "mock-target"}, "ttl_expires_at": time.Now().UTC().Add(time.Hour),
		"route":        route,
		"trigger_rule": map[string]any{"from_states": []string{"idle"}, "to_states": []string{"ready"}},
	}
	callWatchTool(t, client, "watch_create", create, http.StatusBadRequest, nil)
	route["entry_mode"] = "shared_hub"
	var watch Watch
	callWatchTool(t, client, "watch_create", create, http.StatusOK, &watch)
	if watch.Route.EntryMode != "shared_hub" || watch.Route.CardTag != cardTag || watch.TriggerRule == nil ||
		!slices.Equal(watch.TriggerRule.ToStates, []string{"ready"}) || !slices.Equal(watch.TriggerRule.FromStates, []string{"idle"}) {
		t.Fatalf("MCP create returned route %+v and rule %+v", watch.Route, watch.TriggerRule)
	}

	update := map[string]any{"actor_id": actor, "watch_id": watch.ID, "trigger_rule": map[string]any{
		"notify_on_initial": true, "from_states": []string{"idle"}, "to_states": []string{"ready"},
	}}
	callWatchTool(t, client, "watch_update", update, http.StatusOK, nil)
	postWatchEvent(t, s, watch.TenantID, sampleWatchEvent(watch, "filtered", map[string]any{"target_key": "other", "state": "blocked"}), http.StatusOK)
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchReports) != 0 || len(state.WatchOutbox) != 0 {
		t.Fatal("initial sample outside to_states produced a report or wakeup")
	}
	postWatchEvent(t, s, watch.TenantID, sampleWatchEvent(watch, "initial-ready", map[string]any{"state": "ready"}), http.StatusOK)
	state = readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 1 {
		t.Fatalf("initial sample produced %d queued wakeups, want 1", len(state.WatchOutbox))
	}
	s.deliverWatchTenant(t.Context(), receiver.Client(), watch.TenantID, state.WatchOutbox[0].NextAttemptAt)
	select {
	case payload := <-received:
		want := WatchTransitionDiff{CurrentState: "ready"}
		if payload.Route != watch.Route || payload.Kind != "transition" || payload.TransitionDiff == nil || *payload.TransitionDiff != want {
			t.Fatalf("Shell wakeup route = %+v, kind = %q, diff = %+v", payload.Route, payload.Kind, payload.TransitionDiff)
		}
	default:
		t.Fatal("shared hub wakeup did not reach Shell")
	}

	update["trigger_rule"] = nil
	callWatchTool(t, client, "watch_update", update, http.StatusOK, nil)
	postWatchEvent(t, s, watch.TenantID, sampleWatchEvent(watch, "legacy", nil), http.StatusOK)
	state = readResourceState(t, s, watch.TenantID)
	if state.Watches[watch.ID].TriggerRule != nil || len(state.WatchSnapshots) != 0 ||
		len(state.WatchOutbox) != 1 || state.WatchOutbox[0].Kind != "event" || state.WatchOutbox[0].TransitionDiff != nil {
		t.Fatal("clearing the rule did not restore ordinary event reporting and remove snapshots")
	}
}
