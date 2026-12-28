package automation

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strconv"
	"strings"
	"testing"
	"time"
)

func createMockPregelWatch(t *testing.T, s *service, target map[string]any, policy *WatchNotifyPolicy, budget int) Watch {
	t.Helper()
	watch, err := s.createWatch(Watch{
		TenantID: "orchard", OwnerID: "mock-owner", Scope: "personal", SensorType: "pregel",
		TargetSpec: target, TriggerKind: "state_transition", NotifyPolicy: policy, DailyWakeBudget: budget,
		TTLExpiresAt: time.Now().UTC().Add(24 * time.Hour),
	})
	if err != nil {
		t.Fatal(err)
	}
	return watch
}

func mockPregelRun(sequence int) RemoteRun {
	return RemoteRun{
		ID: fmt.Sprintf("%032x", sequence), TenantID: "orchard", PoolID: "pool", MachineName: "orchard-box",
		TaskID: "job", TaskName: "Mock job", Source: "local", State: "running", CreatedBy: "mock-operator",
	}
}

func saveMockPregelRun(t *testing.T, s *service, run RemoteRun) {
	t.Helper()
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	if err := s.store.change(run.TenantID, func(state *tenantState) error {
		state.Runs[run.ID] = run
		return nil
	}); err != nil {
		t.Fatal(err)
	}
}

func reportMockPregelRun(t *testing.T, s *service, run RemoteRun, status, detail string) RemoteRun {
	t.Helper()
	saveMockPregelRun(t, s, run)
	return postAgentRunReport(t, s, run.ID, ReportRequest{MachineName: run.MachineName, State: status, Detail: detail})
}

func savedPregelReport(t *testing.T, s *service, watch Watch, run RemoteRun) WatchReport {
	t.Helper()
	return policyEventReport(t, s, watch, "pregel:"+watch.ID+":"+run.ID+":"+run.State)
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPregelAgentTerminalRunsUseBaselineAndSignedWakeups(t *testing.T) {
	s := mockService(t)
	hook := mockWatchHook("mock-shell", "http://127.0.0.1/shell")
	configureMockWatchHooks(t, s, hook)
	watch := createMockPregelWatch(t, s, map[string]any{"task_id": "job"}, &WatchNotifyPolicy{AllGreen: "always"}, 0)

	first := reportMockPregelRun(t, s, mockPregelRun(1), "failed", "mock validation failed")
	reopenWatchStore(t, s)
	second := reportMockPregelRun(t, s, mockPregelRun(2), "failed", "mock validation failed")
	recovered := reportMockPregelRun(t, s, mockPregelRun(3), "succeeded", "mock validation passed")
	state := readResourceState(t, s, watch.TenantID)
	if state.SchemaVersion != 1 || len(state.WatchReports) != 3 || len(state.WatchOutbox) != 3 || len(state.WatchSeenEvents) != 3 {
		t.Fatalf("expected three persisted report, outbox and dedup records, got %d/%d/%d",
			len(state.WatchReports), len(state.WatchOutbox), len(state.WatchSeenEvents))
	}
	expected := map[string]WatchReport{}
	var fingerprint string
	for i, run := range []RemoteRun{first, second, recovered} {
		report := savedPregelReport(t, s, watch, run)
		diff := report.BaselineDiff
		if diff == nil || diff.Status != []string{"first_failure", "consecutive_failure", "recovered"}[i] ||
			diff.ConsecutiveFailures != []int{1, 2, 0}[i] || diff.SameRootCause != (i == 1) {
			t.Fatalf("run %s baseline = %+v", run.ID, diff)
		}
		if i == 0 {
			fingerprint = diff.Fingerprint
			if fingerprint == "" {
				t.Fatal("failure detail did not seed the baseline fingerprint")
			}
		} else if i == 1 && diff.Fingerprint != fingerprint {
			t.Fatalf("same failure changed fingerprint to %q", diff.Fingerprint)
		}
		facts := map[string]string{
			"run_id": run.ID, "task_id": run.TaskID, "task_name": run.TaskName, "machine_name": run.MachineName,
			"pool_id": run.PoolID, "status": run.State, "raw_state": run.State, "detail": run.Detail,
			"target_key": run.TaskID, "created_by": run.CreatedBy,
		}
		for key, want := range facts {
			if report.FactsSnapshot[key] != want {
				t.Fatalf("Pregel fact %s = %v, want %q", key, report.FactsSnapshot[key], want)
			}
		}
		if len(report.EvidenceRefs) != 1 || report.EvidenceRefs[0] != (WatchEvidenceRef{
			Kind: "pregel_run", Label: run.TaskName + " @ " + run.MachineName, Ref: run.ID,
		}) {
			t.Fatalf("Pregel run evidence = %+v", report.EvidenceRefs)
		}
		expected[report.ID] = report
	}
	reopenWatchStore(t, s)
	client := &http.Client{Transport: transportFunc(func(r *http.Request) (*http.Response, error) {
		defer r.Body.Close()
		raw, err := io.ReadAll(r.Body)
		if err != nil {
			t.Fatal(err)
		}
		var wakeup watchWakeup
		if err := json.Unmarshal(raw, &wakeup); err != nil {
			t.Fatal(err)
		}
		prefix := s.config.Protocol.WebhookHeaderPrefix
		stamp := r.Header.Get(prefix + "-Timestamp")
		if _, err := strconv.ParseInt(stamp, 10, 64); err != nil {
			t.Fatalf("invalid wakeup timestamp %q", stamp)
		}
		mac := hmac.New(sha256.New, []byte(hook.Secret))
		mac.Write([]byte(stamp + "."))
		mac.Write(raw)
		if r.Method != http.MethodPost || r.Header.Get(prefix+"-Signature") != "sha256="+hex.EncodeToString(mac.Sum(nil)) ||
			r.Header.Get(prefix+"-Event-Id") != wakeup.DeliveryID {
			t.Fatal("Pregel wakeup did not use the existing HMAC protocol")
		}
		want, exists := expected[wakeup.ReportID]
		if !exists || wakeup.WatchID != watch.ID || wakeup.BaselineDiff == nil || *wakeup.BaselineDiff != *want.BaselineDiff ||
			wakeup.FactsSnapshot["run_id"] != want.FactsSnapshot["run_id"] {
			t.Fatalf("unexpected Pregel wakeup: %+v", wakeup)
		}
		delete(expected, wakeup.ReportID)
		return &http.Response{StatusCode: http.StatusNoContent, Body: io.NopCloser(strings.NewReader(""))}, nil
	})}
	s.deliverWatchTenant(t.Context(), client, watch.TenantID, time.Now().UTC())
	if len(expected) != 0 || len(readResourceState(t, s, watch.TenantID).WatchOutbox) != 0 {
		t.Fatal("persisted Pregel wakeups did not settle after HTTP success")
	}

	session := connectMemoryMCP(t, s)
	report := savedPregelReport(t, s, watch, recovered)
	callWatchTool(t, session, "report_ack_delivery", map[string]any{
		"actor_id": watch.OwnerID, "report_id": report.ID, "external_message_id": "mock-pregel-message",
	}, http.StatusOK, nil)
	var resolved watchReportResult
	callWatchTool(t, session, "report_resolve_by_message", map[string]any{
		"actor_id": watch.OwnerID, "external_message_id": "mock-pregel-message",
	}, http.StatusOK, &resolved)
	if resolved.Report.ID != report.ID || resolved.Watch.ID != watch.ID ||
		len(resolved.Report.EvidenceRefs) != 1 || resolved.Report.EvidenceRefs[0].Ref != recovered.ID {
		t.Fatalf("message resolved to the wrong Pregel run: %+v", resolved)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPregelFiltersMatchingActiveTenantRoots(t *testing.T) {
	s := mockService(t)
	filter := map[string]any{"task_id": "job", "task_name": "Mock job", "pool_id": "pool", "machine_name": "orchard-box"}
	matched := createMockPregelWatch(t, s, filter, nil, 0)
	all := createMockPregelWatch(t, s, map[string]any{}, nil, 0)
	paused := createMockPregelWatch(t, s, filter, nil, 0)
	if _, err := s.pauseWatch(paused.TenantID, paused.ID); err != nil {
		t.Fatal(err)
	}
	mockWatch(t, s, matched.TenantID, "other-sensor")
	expired := createMockPregelWatch(t, s, filter, nil, 0)
	if err := s.store.change(expired.TenantID, func(state *tenantState) error {
		expired.TTLExpiresAt = expired.CreatedAt
		state.Watches[expired.ID] = expired
		return nil
	}); err != nil {
		t.Fatal(err)
	}

	for i, change := range []func(*RemoteRun){
		func(r *RemoteRun) { r.TaskID = "other-task" },
		func(r *RemoteRun) { r.TaskName = "mock job" },
		func(r *RemoteRun) { r.PoolID = "other-pool" },
		func(r *RemoteRun) { r.MachineName = "ORCHARD-BOX" },
		func(r *RemoteRun) { r.TaskID, r.TaskName = "", "Fallback target" },
		func(r *RemoteRun) { r.ParentRunID = "sample-parent" },
		func(r *RemoteRun) { r.TenantID = "meadow" },
	} {
		run := mockPregelRun(i + 1)
		change(&run)
		saveMockPregelRun(t, s, run)
		run.State = "failed"
		saveMockPregelRun(t, s, run)
	}
	good := mockPregelRun(8)
	saveMockPregelRun(t, s, good)
	good.State = "completed"
	saveMockPregelRun(t, s, good)
	state := readResourceState(t, s, matched.TenantID)
	byWatch := map[string]int{}
	for _, report := range state.WatchReports {
		byWatch[report.WatchID]++
		if report.FactsSnapshot["run_id"] == mockPregelRun(5).ID && report.FactsSnapshot["target_key"] != "Fallback target" {
			t.Fatalf("run without a task ID did not use the task name: %+v", report.FactsSnapshot)
		}
	}
	if len(byWatch) != 2 || byWatch[all.ID] != 6 || byWatch[matched.ID] != 1 {
		t.Fatalf("Pregel targeting produced unexpected reports by Watch: %+v", byWatch)
	}
	if report := savedPregelReport(t, s, matched, good); report.FactsSnapshot["status"] != "succeeded" {
		t.Fatalf("completed alias did not map to success: %+v", report.FactsSnapshot)
	}
	if len(readResourceState(t, s, "meadow").WatchReports) != 0 {
		t.Fatal("another tenant's run triggered a Watch")
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPregelUsesExistingSilenceCancellationAndMemoryPolicies(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	ignore := true
	watch := createMockPregelWatch(t, s, map[string]any{}, &WatchNotifyPolicy{AllGreen: "silent", IgnoreAborted: &ignore}, 0)
	green := mockPregelRun(1)
	saveMockPregelRun(t, s, green)
	green.State = "completed"
	saveMockPregelRun(t, s, green)
	cancelled := reportMockPregelRun(t, s, mockPregelRun(2), "cancelled", "mock cancel")
	canceled := mockPregelRun(3)
	saveMockPregelRun(t, s, canceled)
	canceled.State = "canceled"
	saveMockPregelRun(t, s, canceled)
	if _, err := s.putWatchMemory(watch, WatchMemoryRule{RuleKind: "suppress_target", TargetPattern: "JOB"}, watch.OwnerID); err != nil {
		t.Fatal(err)
	}
	byTask := reportMockPregelRun(t, s, mockPregelRun(4), "failed", "mock check")
	if _, err := s.putWatchMemory(watch, WatchMemoryRule{RuleKind: "suppress_target", TargetPattern: "ORCHARD-BOX"}, watch.OwnerID); err != nil {
		t.Fatal(err)
	}
	machineRun := mockPregelRun(5)
	machineRun.TaskID, machineRun.TaskName = "different-task", "Other sample"
	byMachine := reportMockPregelRun(t, s, machineRun, "failed", "mock check")

	for i, run := range []RemoteRun{green, cancelled, canceled, byTask, byMachine} {
		want := []string{"all_green_silent", "aborted_filtered", "aborted_filtered", "memory_suppressed", "memory_suppressed"}[i]
		if report := savedPregelReport(t, s, watch, run); report.SuppressedReason != want {
			t.Fatalf("run %s suppression = %q, want %q", run.ID, report.SuppressedReason, want)
		}
	}
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 0 || len(state.WatchReports) != 5 {
		t.Fatalf("suppressed Pregel reports: reports=%d, outbox=%d", len(state.WatchReports), len(state.WatchOutbox))
	}
	audited := 0
	for _, entry := range state.WatchAudit {
		if entry.Stage == "policy_suppressed" {
			audited++
			if state.WatchReports[entry.ReportID].SuppressedReason != entry.Detail {
				t.Fatalf("Pregel policy audit disagrees with the report: %+v", entry)
			}
		}
	}
	if audited != len(state.WatchReports) {
		t.Fatalf("Pregel policy audit covers %d of %d reports", audited, len(state.WatchReports))
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPregelHeartbeatsAndSharedEventIDsDoNotRepeatReports(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	watch := createMockPregelWatch(t, s, map[string]any{}, nil, 0)
	first := reportMockPregelRun(t, s, mockPregelRun(1), "failed", "mock failure")
	reopenWatchStore(t, s)
	for _, detail := range []string{first.Detail, "mock terminal detail refreshed"} {
		postAgentRunReport(t, s, first.ID, ReportRequest{MachineName: first.MachineName, State: first.State, Detail: detail})
	}
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchReports) != 1 || len(state.WatchOutbox) != 1 || len(state.WatchAudit) != 3 {
		t.Fatalf("terminal heartbeats emitted Watch records: reports=%d, outbox=%d, audit=%d",
			len(state.WatchReports), len(state.WatchOutbox), len(state.WatchAudit))
	}
	second := mockPregelRun(2)
	eventID := "pregel:" + watch.ID + ":" + second.ID + ":failed"
	postWatchEvent(t, s, watch.TenantID, WatchEvent{EventID: eventID, WatchID: watch.ID,
		EventKind: "run_finished", OccurredAt: time.Now().UTC()}, http.StatusOK)
	reportMockPregelRun(t, s, second, "failed", "mock failure")
	state = readResourceState(t, s, watch.TenantID)
	last := state.WatchAudit[len(state.WatchAudit)-1]
	if len(state.WatchReports) != 2 || len(state.WatchOutbox) != 2 || last.Stage != "event_duplicate" || last.EventID != eventID {
		t.Fatalf("Pregel bypassed Sensor event deduplication: %+v", last)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchPregelUsesSharedQuietDigestAndWakeBudget(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	local := time.Now().UTC().Add(8 * time.Hour)
	quietHours := &WatchQuietHours{Start: local.Add(-2 * time.Hour).Format("15:04"), End: local.Add(2 * time.Hour).Format("15:04")}
	quiet := createMockPregelWatch(t, s, map[string]any{}, &WatchNotifyPolicy{QuietHours: quietHours}, 0)
	budget := createMockPregelWatch(t, s, map[string]any{}, nil, 1)
	first := reportMockPregelRun(t, s, mockPregelRun(1), "failed", "mock first failure")
	second := reportMockPregelRun(t, s, mockPregelRun(2), "failed", "mock second failure")
	state := readResourceState(t, s, quiet.TenantID)
	if len(state.WatchDeferred[quiet.ID]) != 2 || len(state.WatchOutbox) != 1 || !state.WatchWakeCounters[budget.ID].Tripped ||
		savedPregelReport(t, s, budget, first).SuppressedReason != "" ||
		savedPregelReport(t, s, budget, second).SuppressedReason != "wake_budget_exceeded" {
		t.Fatal("Pregel did not use the existing quiet-hours and wake-budget rules")
	}
	s.advanceWatchTimers(state.WatchDeferred[quiet.ID][0].ReadyAt)
	state = readResourceState(t, s, quiet.TenantID)
	if len(state.WatchDeferred) != 0 || len(state.WatchOutbox) != 2 {
		t.Fatal("Pregel quiet-hours entries did not flush into one wakeup")
	}
	for _, wakeup := range state.WatchOutbox {
		if wakeup.WatchID == quiet.ID && wakeup.Kind == "digest" && wakeup.FactsSnapshot["report_count"] == float64(2) &&
			len(wakeup.EvidenceRefs) == 2 {
			return
		}
	}
	t.Fatal("Pregel digest lost summary or evidence")
}
