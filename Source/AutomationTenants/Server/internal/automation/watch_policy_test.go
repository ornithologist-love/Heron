package automation

import (
	"fmt"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func policyWatch(t *testing.T, policy *WatchNotifyPolicy, budget int) (*service, Watch) {
	t.Helper()
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	watch, err := s.createWatch(Watch{
		TenantID: "orchard", OwnerID: "mock-owner", Scope: "personal", SensorType: "sample",
		TriggerKind: "terminal_batch", TargetSpec: map[string]any{"sample": "fixture"}, BatchMaxWaitSeconds: 60,
		TTLExpiresAt: time.Date(2090, 1, 1, 0, 0, 0, 0, time.UTC), NotifyPolicy: policy, DailyWakeBudget: budget,
	})
	if err != nil {
		t.Fatal(err)
	}
	return s, watch
}

func policyEventReport(t *testing.T, s *service, watch Watch, eventID string) WatchReport {
	t.Helper()
	for _, report := range readResourceState(t, s, watch.TenantID).WatchReports {
		if report.EventID == eventID {
			return report
		}
	}
	t.Fatalf("missing report for event %q", eventID)
	return WatchReport{}
}

func recordPolicyReport(t *testing.T, s *service, watch Watch, at time.Time, status, cause string) WatchReport {
	t.Helper()
	id := at.Format(time.RFC3339Nano)
	s.store.mu.Lock()
	err := s.store.change(watch.TenantID, func(state *tenantState) error {
		s.store.addWatchReport(state, WatchReport{
			WatchID: watch.ID, EventID: id, Kind: "event", CreatedAt: at,
			FactsSnapshot: map[string]any{"status": status, "error_summary": cause},
			EvidenceRefs:  []WatchEvidenceRef{{Kind: "artifact", URL: "https://example.invalid/evidence/" + id}},
		}, false)
		return nil
	})
	s.store.mu.Unlock()
	if err != nil {
		t.Fatal(err)
	}
	return policyEventReport(t, s, watch, id)
}

func policyTime(hour, minute int) time.Time {
	return time.Date(2040, 12, 3, hour, minute, 0, 0, time.UTC)
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyBaselineRestoresAndRecognizesRecovery(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{AllGreen: "always"}, 0)
	post := func(id, target, status string, steps ...any) WatchReport {
		facts := map[string]any{"status": status, "target_key": target, "failed_steps": steps}
		postWatchEvent(t, s, watch.TenantID, WatchEvent{EventID: id, WatchID: watch.ID, OccurredAt: policyTime(8, 0),
			EventKind: "run_finished", Facts: facts}, http.StatusOK)
		return policyEventReport(t, s, watch, id)
	}
	step := func(id, run string) map[string]any {
		return map[string]any{"task_id": id, "name": id, "run_id": run, "url": "https://example.invalid/" + run}
	}
	first := post("one", "sample", "FAILED", step("prepare", "1"), step("check", "1"))
	reopenWatchStore(t, s)
	second := post("two", "sample", "failed", step("check", "2"), step("prepare", "2"))
	independent := post("other", "other-sample", "failed", step("check", "3"))
	recovered := post("three", "sample", "SUCCEED")
	if diff := first.BaselineDiff; diff == nil || diff.Status != "first_failure" || diff.ConsecutiveFailures != 1 || diff.Fingerprint == "" {
		t.Fatalf("first failure diff = %+v", diff)
	}
	if diff := second.BaselineDiff; diff == nil || diff.Status != "consecutive_failure" ||
		diff.ConsecutiveFailures != 2 || !diff.SameRootCause || diff.Fingerprint != first.BaselineDiff.Fingerprint {
		t.Fatalf("second failure diff = %+v", diff)
	}
	if diff := independent.BaselineDiff; diff == nil || diff.Status != "first_failure" {
		t.Fatalf("independent target diff = %+v", diff)
	}
	if diff := recovered.BaselineDiff; diff == nil || diff.Status != "recovered" || diff.Fingerprint != "" || diff.ConsecutiveFailures != 0 {
		t.Fatalf("recovery diff = %+v", diff)
	}
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 4 {
		t.Fatalf("expected each baseline report to queue once, got %d", len(state.WatchOutbox))
	}
	for _, entry := range state.WatchOutbox {
		diff := state.WatchReports[entry.ReportID].BaselineDiff
		if entry.BaselineDiff == nil || diff == nil || *entry.BaselineDiff != *diff {
			t.Fatalf("wakeup %q is missing its persisted baseline diff", entry.DeliveryID)
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyCountsOneTerminalResultAfterPartialBatch(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{AllGreen: "silent"}, 0)
	post := func(eventID, itemKey, status string) WatchEvent {
		event := WatchEvent{EventID: eventID, WatchID: watch.ID, EventKind: "batch_item", OccurredAt: policyTime(1, 0),
			BatchKey: "sample-batch", BatchExpectedItems: 3, ItemKey: itemKey, ItemStatus: status}
		if status == "failed" {
			event.Facts = map[string]any{"error_summary": "mock-check-failed"}
		}
		postWatchEvent(t, s, watch.TenantID, event, http.StatusOK)
		return event
	}
	first := post("one", "first", "failed")
	batch := savedWatchBatch(t, readResourceState(t, s, watch.TenantID), first)
	s.advanceWatchTimers(batch.DeadlineAt)
	post("two", "second", "succeeded")
	if state := readResourceState(t, s, watch.TenantID); len(state.WatchBaselines) != 0 || len(state.WatchOutbox) != 2 {
		t.Fatalf("partial batch advanced the baseline or lost a wakeup: %+v", state.WatchBaselines)
	}
	post("three", "third", "succeeded")
	report := policyEventReport(t, s, watch, "three")
	if diff := report.BaselineDiff; report.Kind != "incremental" || report.SuppressedReason != "" ||
		diff == nil || diff.Status != "first_failure" || diff.ConsecutiveFailures != 1 || diff.Fingerprint == "" {
		t.Fatalf("final report did not account for earlier failed members: %+v, diff %+v", report, diff)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicySilencesOnlyConfirmedAllGreen(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{AllGreen: "silent"}, 0)
	report := recordPolicyReport(t, s, watch, policyTime(1, 0), "succeeded", "")
	state := readResourceState(t, s, watch.TenantID)
	if report.SuppressedReason != "all_green_silent" || len(state.WatchOutbox) != 0 {
		t.Fatalf("all-green report = %+v, pending = %d", report, len(state.WatchOutbox))
	}
	unknown := recordPolicyReport(t, s, watch, policyTime(1, 1), "pending", "")
	if unknown.SuppressedReason != "" || len(readResourceState(t, s, watch.TenantID).WatchOutbox) != 1 {
		t.Fatalf("unconfirmed report was filtered: %+v", unknown)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyFiltersAbortsOnlyWhenEnabled(t *testing.T) {
	on, off := true, false
	for _, test := range []struct {
		name   string
		policy *WatchNotifyPolicy
		filter bool
	}{
		{"configured", &WatchNotifyPolicy{IgnoreAborted: &on}, true},
		{"policy default", &WatchNotifyPolicy{}, true},
		{"opt out", &WatchNotifyPolicy{IgnoreAborted: &off}, false},
		{"M1", nil, false},
	} {
		t.Run(test.name, func(t *testing.T) {
			s, watch := policyWatch(t, test.policy, 0)
			postWatchEvent(t, s, watch.TenantID, WatchEvent{
				EventID: "aborted", WatchID: watch.ID, EventKind: "batch_closed",
				BatchKey: "sample-batch", OccurredAt: policyTime(1, 0), Aborted: true,
			}, http.StatusOK)
			report := policyEventReport(t, s, watch, "aborted")
			state := readResourceState(t, s, watch.TenantID)
			if test.filter {
				if report.SuppressedReason != "aborted_filtered" || len(state.WatchOutbox) != 0 {
					t.Fatalf("aborted report = %+v, pending = %d", report, len(state.WatchOutbox))
				}
			} else if report.SuppressedReason != "" || len(state.WatchOutbox) != 1 {
				t.Fatalf("abort wakeup missing: %+v", report)
			}
			if test.policy == nil && (report.BaselineDiff != nil || len(state.WatchBaselines) != 0 || len(state.WatchWakeCounters) != 0) {
				t.Fatalf("legacy Watch acquired policy state: %+v", report)
			}
		})
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyThrottlesRepeatedRootCauseUntilWindowEnds(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{ThrottleSeconds: 60}, 0)
	at := policyTime(5, 0)
	recordPolicyReport(t, s, watch, at, "failed", "mock-check-failed")
	throttled := recordPolicyReport(t, s, watch, at.Add(time.Second), "failed", "mock-check-failed")
	reopenWatchStore(t, s)
	if throttled.SuppressedReason != "throttled_same_root_cause" || len(s.store.states[watch.TenantID].WatchOutbox) != 1 {
		t.Fatalf("repeat report was not folded: %+v", throttled)
	}
	allowed := recordPolicyReport(t, s, watch, at.Add(time.Minute), "failed", "mock-check-failed")
	other := recordPolicyReport(t, s, watch, at.Add(61*time.Second), "failed", "mock-other-cause")
	state := readResourceState(t, s, watch.TenantID)
	if allowed.SuppressedReason != "" || allowed.BaselineDiff == nil || allowed.BaselineDiff.SuppressedCount != 1 ||
		other.SuppressedReason != "" || other.BaselineDiff == nil || other.BaselineDiff.SameRootCause ||
		len(state.WatchOutbox) != 3 || state.WatchBaselines[watch.ID].SuppressedCount != 0 {
		t.Fatalf("wakeup after throttling: %+v, different root cause: %+v", allowed, other)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyCrossMidnightQuietHoursFlushOneDurableDigest(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{QuietHours: &WatchQuietHours{Start: "23:00", End: "07:00"}}, 1)
	first := recordPolicyReport(t, s, watch, policyTime(15, 0), "failed", "mock-failure") // 23:00 local
	second := recordPolicyReport(t, s, watch, policyTime(22, 0), "succeeded", "")         // 06:00 local
	end := policyTime(23, 0)
	s.advanceWatchTimers(end.Add(-time.Second))
	saved := readResourceState(t, s, watch.TenantID)
	if first.SuppressedReason != "deferred_digest" || second.SuppressedReason != "deferred_digest" ||
		len(saved.WatchDeferred[watch.ID]) != 2 || len(saved.WatchOutbox) != 0 {
		t.Fatalf("quiet window queued a wakeup or lost deferred reports: %+v", saved.WatchDeferred)
	}
	reopenWatchStore(t, s)
	s.advanceWatchTimers(end)
	s.advanceWatchTimers(end.Add(time.Minute))
	saved = readResourceState(t, s, watch.TenantID)
	if len(saved.WatchDeferred) != 0 || len(saved.WatchOutbox) != 1 || len(saved.WatchReports) != 3 {
		t.Fatalf("expected exactly one digest, pending = %d, outbox = %d, reports = %d",
			len(saved.WatchDeferred), len(saved.WatchOutbox), len(saved.WatchReports))
	}
	digest := saved.WatchReports[saved.WatchOutbox[0].ReportID]
	counts, _ := digest.FactsSnapshot["outcome_counts"].(map[string]any)
	reports, _ := digest.FactsSnapshot["reports"].([]any)
	if digest.Kind != "digest" || digest.FactsSnapshot["report_count"] != float64(2) ||
		counts["failed"] != float64(1) || counts["succeeded"] != float64(1) || len(reports) != 2 ||
		len(digest.EvidenceRefs) != 2 {
		t.Fatalf("digest lost statistics or evidence: %+v", digest)
	}
	for i, original := range []WatchReport{first, second} {
		entry, _ := reports[i].(map[string]any)
		facts, _ := entry["facts_snapshot"].(map[string]any)
		if entry["report_id"] != original.ID || facts["status"] != original.FactsSnapshot["status"] ||
			digest.EvidenceRefs[i] != original.EvidenceRefs[0] {
			t.Fatalf("digest entry does not preserve the original report: %+v", entry)
		}
	}
	if counter := saved.WatchWakeCounters[watch.ID]; counter.Count != 1 || counter.Day != "2040-12-04" || counter.Tripped {
		t.Fatalf("digest did not use one wakeup on the local day: %+v", counter)
	}
	later := recordPolicyReport(t, s, watch, end.Add(2*time.Minute), "failed", "mock-urgent")
	if later.SuppressedReason != "wake_budget_exceeded" || len(readResourceState(t, s, watch.TenantID).WatchOutbox) != 1 {
		t.Fatalf("later report bypassed the budget used by the digest: %+v", later)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyAllGreenDigestWaitsForDailyBoundary(t *testing.T) {
	s, watch := policyWatch(t, &WatchNotifyPolicy{AllGreen: "digest"}, 0)
	green := recordPolicyReport(t, s, watch, policyTime(1, 0), "succeeded", "")
	nextDay := policyTime(0, 0).AddDate(0, 0, 1)
	s.advanceWatchTimers(nextDay.Add(-time.Second))
	state := readResourceState(t, s, watch.TenantID)
	if green.SuppressedReason != "deferred_digest" || len(state.WatchDeferred[watch.ID]) != 1 || len(state.WatchOutbox) != 0 {
		t.Fatalf("all-green digest was sent before midnight: %+v", green)
	}
	s.advanceWatchTimers(nextDay)
	state = readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 1 || state.WatchOutbox[0].Kind != "digest" || len(state.WatchDeferred) != 0 {
		t.Fatalf("all-green digest did not flush at midnight: %+v", state.WatchOutbox)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyDailyBudgetTripsAndResetsOnNextDay(t *testing.T) {
	s, watch := policyWatch(t, nil, 1)
	configureMockWatchHooks(t, s, mockWatchHook("first", "http://127.0.0.1/first"), mockWatchHook("second", "http://127.0.0.1/second"))
	recordPolicyReport(t, s, watch, policyTime(3, 0), "failed", "mock-failure")
	exceeded := recordPolicyReport(t, s, watch, policyTime(4, 0), "failed", "mock-failure")
	state := readResourceState(t, s, watch.TenantID)
	if counter := state.WatchWakeCounters[watch.ID]; !counter.Tripped || counter.Count != 1 || counter.Day != "2040-12-03" ||
		exceeded.SuppressedReason != "wake_budget_exceeded" || len(state.WatchOutbox) != 2 {
		t.Fatalf("budget did not trip after one logical wakeup: %+v, report %+v", counter, exceeded)
	}
	reopenWatchStore(t, s)
	tomorrow := policyTime(0, 0).AddDate(0, 0, 1)
	s.advanceWatchTimers(tomorrow)
	if counter := readResourceState(t, s, watch.TenantID).WatchWakeCounters[watch.ID]; counter.Day != "2040-12-04" || counter.Count != 0 || counter.Tripped {
		t.Fatalf("next-day budget did not reset: %+v", counter)
	}
	next := recordPolicyReport(t, s, watch, tomorrow, "failed", "mock-failure")
	if next.SuppressedReason != "" || len(readResourceState(t, s, watch.TenantID).WatchOutbox) != 4 {
		t.Fatalf("next-day wakeup was filtered: %+v", next)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPolicyMCPValidatesAndPersistsOptIn(t *testing.T) {
	s := mockService(t)
	s.config.MCP = &mcpConfig{TenantIDs: []string{"orchard"}, BearerToken: mockWatchMCPToken}
	server := httptest.NewServer(s.automationMCP())
	t.Cleanup(server.Close)
	client := connectWatchMCP(t, server.URL+"/automation", mockWatchMCPToken)
	args := map[string]any{
		"actor_id": "mock-operator", "scope": "personal", "sensor_type": "sample", "trigger_kind": "state_transition",
		"target_spec": map[string]any{"sample": "fixture"}, "ttl_expires_at": policyTime(0, 0),
		"daily_wake_budget": 3,
	}
	for i, policy := range []map[string]any{
		{"all_green": "unknown"},
		{"throttle_seconds": -1},
		{"quiet_hours": map[string]any{"start": "25:00", "end": "07:00"}},
	} {
		t.Run(fmt.Sprintf("invalid-policy-%d", i), func(t *testing.T) {
			args["notify_policy"] = policy
			callWatchTool(t, client, "watch_create", args, http.StatusBadRequest, nil)
		})
	}
	args["notify_policy"] = map[string]any{"all_green": "digest", "ignore_aborted": false,
		"quiet_hours": map[string]any{"start": "23:00", "end": "07:00", "timezone_offset_minutes": -300}}
	args["daily_wake_budget"] = -1
	callWatchTool(t, client, "watch_create", args, http.StatusBadRequest, nil)
	args["daily_wake_budget"] = 3
	var watch Watch
	callWatchTool(t, client, "watch_create", args, http.StatusOK, &watch)
	state := readResourceState(t, s, "orchard")
	policy := state.Watches[watch.ID].NotifyPolicy
	if policy == nil || policy.AllGreen != "digest" || policy.IgnoreAborted == nil || *policy.IgnoreAborted ||
		policy.QuietHours == nil || policy.QuietHours.TimezoneOffsetMinutes != -300 ||
		state.Watches[watch.ID].DailyWakeBudget != 3 || state.SchemaVersion != 1 {
		t.Fatalf("MCP did not persist the Watch policy and budget: %+v", state.Watches[watch.ID])
	}
}
