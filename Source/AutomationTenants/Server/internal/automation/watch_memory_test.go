package automation

import (
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"slices"
	"strings"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

func connectMemoryMCP(t *testing.T, s *service) *mcp.ClientSession {
	t.Helper()
	s.config.MCP = &mcpConfig{TenantIDs: []string{"orchard"}, BearerToken: mockWatchMCPToken}
	server := httptest.NewServer(s.automationMCP())
	t.Cleanup(server.Close)
	return connectWatchMCP(t, server.URL+"/automation", mockWatchMCPToken)
}

type mockWatchAuditPage struct {
	Items      []WatchAuditEntry `json:"items"`
	NextOffset int               `json:"next_offset"`
	HasMore    bool              `json:"has_more"`
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchMemorySilenceIsAuditedAndExpires(t *testing.T) {
	s, watch := policyWatch(t, nil, 0)
	expires := policyTime(3, 0)
	rule, err := s.putWatchMemory(watch, WatchMemoryRule{RuleKind: "suppress_target", TargetPattern: " mOcK-ChEcK ",
		Note: "known sample issue", ExpiresAt: &expires}, watch.OwnerID)
	if err != nil {
		t.Fatal(err)
	}
	reopenWatchStore(t, s)
	for _, event := range []WatchEvent{
		{EventID: "target", EventKind: "run_finished", Facts: map[string]any{"target_key": "zone/mock-check"}},
		{EventID: "step", EventKind: "state_changed", Facts: map[string]any{"failed_steps": []any{map[string]any{"name": "Mock-Check"}}}},
		{EventID: "batch-member", EventKind: "batch_item", BatchKey: "sample-batch", BatchExpectedItems: 1,
			ItemKey: "sample:MOCK-CHECK", ItemStatus: "failed"},
	} {
		event.WatchID, event.OccurredAt = watch.ID, policyTime(2, 0)
		postWatchEvent(t, s, watch.TenantID, event, http.StatusOK)
		report := policyEventReport(t, s, watch, event.EventID)
		if report.SuppressedReason != "memory_suppressed" {
			t.Fatalf("report %s was not silenced: %+v", event.EventID, report)
		}
	}
	state := readResourceState(t, s, watch.TenantID)
	suppressed := 0
	for _, entry := range state.WatchAudit {
		if entry.Stage == "policy_suppressed" && entry.Detail == "memory_suppressed" &&
			state.WatchReports[entry.ReportID].EventID == entry.EventID {
			suppressed++
		}
	}
	if suppressed != 3 || len(state.WatchOutbox) != 0 || state.WatchMemory[rule.ID].CreatedBy != watch.OwnerID {
		t.Fatalf("restart, audit or suppression failed: audited=%d outbox=%d", suppressed, len(state.WatchOutbox))
	}

	after := recordPolicyReport(t, s, watch, expires, "failed", "mock-check error summary")
	state = readResourceState(t, s, watch.TenantID)
	if after.SuppressedReason != "" || len(state.WatchOutbox) != 1 || state.WatchOutbox[0].ReportID != after.ID {
		t.Fatalf("notification did not resume at expiry: %+v", after)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchMemoryWakeupCarriesOnlyCurrentPreferences(t *testing.T) {
	s, watch := policyWatch(t, nil, 0)
	live, err := s.putWatchMemory(watch, WatchMemoryRule{RuleKind: "preference", Note: "initial preference"}, watch.OwnerID)
	if err != nil {
		t.Fatal(err)
	}
	removed, err := s.putWatchMemory(watch, WatchMemoryRule{RuleKind: "preference", Note: "preference to remove"}, watch.OwnerID)
	if err != nil {
		t.Fatal(err)
	}
	past := time.Date(2000, 1, 1, 0, 0, 0, 0, time.UTC)
	for _, rule := range []WatchMemoryRule{
		{RuleKind: "preference", Note: "expired preference", ExpiresAt: &past},
		{RuleKind: "suppress_target", TargetPattern: "unrelated-sample"},
	} {
		if _, err := s.putWatchMemory(watch, rule, watch.OwnerID); err != nil {
			t.Fatal(err)
		}
	}
	report := createMockWatchReport(t, s, watch, "mock-preferences")
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 1 || len(state.WatchOutbox[0].MemoryRules) != 2 {
		t.Fatalf("queue lost its preference snapshot: %+v", state.WatchOutbox)
	}
	live.Note = "updated preference"
	if _, err := s.putWatchMemory(watch, live, watch.OwnerID); err != nil {
		t.Fatal(err)
	}
	if err := s.deleteWatchMemory(watch, removed.ID); err != nil {
		t.Fatal(err)
	}
	var payload watchWakeup
	client := &http.Client{Transport: transportFunc(func(r *http.Request) (*http.Response, error) {
		defer r.Body.Close()
		if err := json.NewDecoder(r.Body).Decode(&payload); err != nil {
			t.Fatal(err)
		}
		return &http.Response{StatusCode: http.StatusNoContent, Body: io.NopCloser(strings.NewReader(""))}, nil
	})}
	s.deliverWatchTenant(t.Context(), client, watch.TenantID, report.CreatedAt)
	if payload.ReportID != report.ID || len(payload.MemoryRules) != 1 || payload.MemoryRules[0].ID != live.ID ||
		payload.MemoryRules[0].RuleKind != "preference" || payload.MemoryRules[0].Note != live.Note {
		t.Fatalf("Shell got stale or unrelated memory: %+v", payload.MemoryRules)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchMemoryAndUpdateMCPEnforceScope(t *testing.T) {
	s := mockService(t)
	client := connectMemoryMCP(t, s)
	team := createDeliveryWatch(t, s, "team_group", WatchRoute{})
	personal := createDeliveryWatch(t, s, "personal", WatchRoute{})
	var rule WatchMemoryRule
	callWatchTool(t, client, "watch_memory_put", map[string]any{
		"actor_id": team.OwnerID, "watch_id": team.ID, "rule_kind": "preference", "note": "sample preference",
	}, http.StatusOK, &rule)
	const member = "mock-member"
	var listed struct{ Items []WatchMemoryRule }
	callWatchTool(t, client, "watch_memory_list", map[string]any{"actor_id": member, "watch_id": team.ID}, http.StatusOK, &listed)
	if len(listed.Items) != 1 || listed.Items[0].ID != rule.ID || listed.Items[0].CreatedBy != team.OwnerID {
		t.Fatalf("team member's visible rules = %+v", listed.Items)
	}

	for _, watch := range []Watch{team, personal} {
		callWatchTool(t, client, "watch_update", map[string]any{
			"actor_id": member, "is_admin": watch.Scope == "personal", "watch_id": watch.ID, "daily_wake_budget": 1,
		}, http.StatusForbidden, nil)
		callWatchTool(t, client, "watch_memory_put", map[string]any{
			"actor_id": member, "watch_id": watch.ID, "rule_kind": "suppress_target", "target_pattern": "sample",
		}, http.StatusForbidden, nil)
		callWatchTool(t, client, "watch_memory_delete", map[string]any{
			"actor_id": member, "watch_id": watch.ID, "rule_id": rule.ID,
		}, http.StatusForbidden, nil)
	}
	callWatchTool(t, client, "watch_memory_list", map[string]any{
		"actor_id": member, "is_admin": true, "watch_id": personal.ID,
	}, http.StatusForbidden, nil)

	newTTL := team.TTLExpiresAt.Add(time.Hour)
	var updated Watch
	callWatchTool(t, client, "watch_update", map[string]any{
		"actor_id": member, "is_admin": true, "watch_id": team.ID, "ttl_expires_at": newTTL,
		"notify_policy": map[string]any{"all_green": "silent"}, "daily_wake_budget": 2, "batch_max_wait_seconds": 45,
	}, http.StatusOK, &updated)
	if !updated.TTLExpiresAt.Equal(newTTL) || updated.NotifyPolicy == nil || updated.NotifyPolicy.AllGreen != "silent" ||
		updated.DailyWakeBudget != 2 || updated.BatchMaxWaitSeconds != 45 {
		t.Fatalf("Watch update = %+v", updated)
	}
	postWatchEvent(t, s, team.TenantID, WatchEvent{EventID: "green", WatchID: team.ID, OccurredAt: newTTL,
		EventKind: "run_finished", Facts: map[string]any{"status": "succeeded"}}, http.StatusOK)
	if report := policyEventReport(t, s, team, "green"); report.SuppressedReason != "all_green_silent" {
		t.Fatalf("updated policy did not affect the next report: %+v", report)
	}
	callWatchTool(t, client, "watch_update", map[string]any{
		"actor_id": team.OwnerID, "watch_id": team.ID, "ttl_expires_at": time.Date(2000, 1, 1, 0, 0, 0, 0, time.UTC),
	}, http.StatusBadRequest, nil)
	var cleared Watch
	callWatchTool(t, client, "watch_update", map[string]any{
		"actor_id": team.OwnerID, "watch_id": team.ID, "notify_policy": nil, "daily_wake_budget": 0,
	}, http.StatusOK, &cleared)
	if cleared.NotifyPolicy != nil || cleared.DailyWakeBudget != 0 || !cleared.TTLExpiresAt.Equal(newTTL) {
		t.Fatalf("clearing the policy and budget changed unexpected settings: %+v", cleared)
	}

	var replacement WatchMemoryRule
	callWatchTool(t, client, "watch_memory_put", map[string]any{
		"actor_id": member, "is_admin": true, "watch_id": team.ID, "rule_id": rule.ID, "rule_kind": "preference",
		"note": "updated sample preference", "expires_at": time.Date(2000, 1, 1, 0, 0, 0, 0, time.UTC),
	}, http.StatusOK, &replacement)
	if replacement.ID != rule.ID || replacement.CreatedBy != rule.CreatedBy || !replacement.CreatedAt.Equal(rule.CreatedAt) {
		t.Fatalf("rule update did not retain creation metadata: %+v", replacement)
	}
	listArgs := map[string]any{"actor_id": member, "watch_id": team.ID}
	callWatchTool(t, client, "watch_memory_list", listArgs, http.StatusOK, &listed)
	if len(listed.Items) != 0 {
		t.Fatalf("expired rule still listed as active: %+v", listed.Items)
	}
	listArgs["include_expired"] = true
	callWatchTool(t, client, "watch_memory_list", listArgs, http.StatusOK, &listed)
	if len(listed.Items) != 1 || listed.Items[0].ID != rule.ID {
		t.Fatalf("expired rule could not be inspected: %+v", listed.Items)
	}
	callWatchTool(t, client, "watch_memory_delete", map[string]any{
		"actor_id": team.OwnerID, "watch_id": personal.ID, "rule_id": rule.ID,
	}, http.StatusNotFound, nil)
	callWatchTool(t, client, "watch_memory_delete", map[string]any{
		"actor_id": team.OwnerID, "watch_id": team.ID, "rule_id": rule.ID,
	}, http.StatusOK, nil)

	callWatchTool(t, client, "watch_stop", map[string]any{"actor_id": team.OwnerID, "watch_id": team.ID}, http.StatusOK, nil)
	callWatchTool(t, client, "watch_update", map[string]any{
		"actor_id": team.OwnerID, "watch_id": team.ID, "ttl_expires_at": newTTL.Add(time.Hour),
	}, http.StatusConflict, nil)
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchAuditMCPReturnsVisibleReportChainNewestFirst(t *testing.T) {
	s, watch := policyWatch(t, nil, 0)
	report := createMockWatchReport(t, s, watch, "mock-event")
	client := connectMemoryMCP(t, s)
	ack := map[string]any{"actor_id": watch.OwnerID, "report_id": report.ID, "external_message_id": "mock-message"}
	callWatchTool(t, client, "report_ack_delivery", ack, http.StatusOK, nil)
	callWatchTool(t, client, "report_ack_delivery", ack, http.StatusOK, nil)
	reopenWatchStore(t, s)

	var page mockWatchAuditPage
	args := map[string]any{"actor_id": watch.OwnerID, "report_id": report.ID, "limit": 2}
	callWatchTool(t, client, "watch_audit_list", args, http.StatusOK, &page)
	if !page.HasMore || page.NextOffset != 2 || len(page.Items) != 2 {
		t.Fatalf("first audit page = %+v", page)
	}
	entries := slices.Clone(page.Items)
	args["offset"] = page.NextOffset
	callWatchTool(t, client, "watch_audit_list", args, http.StatusOK, &page)
	entries = append(entries, page.Items...)
	if page.HasMore || len(entries) != 4 {
		t.Fatalf("report did not return exactly one complete audit chain: %+v", entries)
	}
	for i, want := range []string{"delivery_acked", "wakeup_queued", "report_created", "event_received"} {
		entry := entries[i]
		if entry.Stage != want || entry.EventID != report.EventID || entry.WatchID != watch.ID ||
			(i < 3 && entry.ReportID != report.ID) || (i == 0 && entry.Detail != "mock-message") {
			t.Fatalf("audit stage %q = %+v", want, entry)
		}
	}
	callWatchTool(t, client, "watch_audit_list", map[string]any{
		"actor_id": "mock-member", "report_id": report.ID,
	}, http.StatusForbidden, nil)
	callWatchTool(t, client, "watch_audit_list", map[string]any{"actor_id": "mock-member"}, http.StatusOK, &page)
	if len(page.Items) != 0 {
		t.Fatalf("private audit entries leaked through the unfiltered query: %+v", page.Items)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchAuditRecordsBatchClosureReplayAndFallbackClaim(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-hook", "http://127.0.0.1/shell"))
	watch := createDeliveryWatch(t, s, "team_group", WatchRoute{FallbackWebhook: "http://127.0.0.1/fallback"})
	// An explicit closure can complete a batch as soon as all known members are terminal.
	err := s.store.change(watch.TenantID, func(state *tenantState) error {
		watch.BatchMaxWaitSeconds = 60
		state.Watches[watch.ID] = watch
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	event := WatchEvent{EventID: "close", EventKind: "batch_closed", WatchID: watch.ID, BatchKey: "sample", OccurredAt: policyTime(3, 0)}
	postWatchEvent(t, s, watch.TenantID, event, http.StatusOK)
	if receipt := postWatchEvent(t, s, watch.TenantID, event, http.StatusOK); !receipt.Duplicate {
		t.Fatal("duplicate event did not return the original receipt")
	}
	report := policyEventReport(t, s, watch, event.EventID)
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchOutbox) != 1 || len(state.WatchReports) != 1 {
		t.Fatal("duplicate event queued another report")
	}
	entry := state.WatchOutbox[0]
	for attempt := 0; attempt <= watchFallbackThreshold; attempt++ {
		fallback, err := s.finishWatchAttempt(watch.TenantID, entry.DeliveryID, false, report.CreatedAt.Add(time.Duration(attempt+1)*time.Minute))
		if err != nil || (fallback != "") != (attempt == watchFallbackThreshold-1) {
			t.Fatalf("fallback attempt %d: url available=%t, err=%v", attempt+1, fallback != "", err)
		}
	}
	client := connectMemoryMCP(t, s)
	var page mockWatchAuditPage
	callWatchTool(t, client, "watch_audit_list", map[string]any{"actor_id": "mock-member", "report_id": report.ID},
		http.StatusOK, &page)
	want := []string{"fallback_sent", "event_duplicate", "wakeup_queued", "report_created", "batch_closed", "event_received"}
	if len(page.Items) != len(want) {
		t.Fatalf("batch report audit = %+v", page.Items)
	}
	for i, stage := range want {
		if page.Items[i].Stage != stage || page.Items[i].BatchID != report.BatchID {
			t.Fatalf("batch audit stage %s = %+v", stage, page.Items[i])
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchAuditKeepsOnlyNewestBoundedEntries(t *testing.T) {
	s := mockService(t)
	watch := createDeliveryWatch(t, s, "team_group", WatchRoute{})
	at := policyTime(0, 0)
	const overflow = 3
	err := s.store.change(watch.TenantID, func(state *tenantState) error {
		for i := range watchAuditLimit + overflow {
			state.addWatchAudit(WatchAuditEntry{WatchID: watch.ID, EventID: fmt.Sprintf("sample-%d", i),
				Stage: "event_received", OccurredAt: at.Add(time.Duration(i) * time.Second)})
		}
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	reopenWatchStore(t, s)
	state := readResourceState(t, s, watch.TenantID)
	if len(state.WatchAudit) != watchAuditLimit || state.SchemaVersion != 1 {
		t.Fatalf("saved audit count=%d, schema=%d", len(state.WatchAudit), state.SchemaVersion)
	}
	client := connectMemoryMCP(t, s)
	var page mockWatchAuditPage
	callWatchTool(t, client, "watch_audit_list", map[string]any{
		"actor_id": watch.OwnerID, "watch_id": watch.ID, "offset": watchAuditLimit - 1, "limit": 1,
	}, http.StatusOK, &page)
	if len(page.Items) != 1 || page.Items[0].EventID != fmt.Sprintf("sample-%d", overflow) || page.HasMore {
		t.Fatalf("audit did not retain the newest span: %+v", page)
	}
}
