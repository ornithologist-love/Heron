package automation

import (
	"context"
	"crypto/rand"
	"encoding/json"
	"slices"
	"strings"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

type WatchMemoryRule struct {
	ID            string     `json:"id,omitempty"`
	WatchID       string     `json:"watch_id,omitempty"`
	RuleKind      string     `json:"rule_kind,omitempty"`
	TargetPattern string     `json:"target_pattern,omitempty"`
	Note          string     `json:"note,omitempty"`
	CreatedBy     string     `json:"created_by,omitempty"`
	ExpiresAt     *time.Time `json:"expires_at,omitempty"`
	CreatedAt     time.Time  `json:"created_at,omitempty,omitzero"`
	UpdatedAt     time.Time  `json:"updated_at,omitempty,omitzero"`
}

func (rule WatchMemoryRule) active(now time.Time) bool {
	return rule.ExpiresAt == nil || now.Before(*rule.ExpiresAt)
}

func (state *tenantState) watchMemoryRules(watchID string, now time.Time, includeExpired bool) []WatchMemoryRule {
	var rules []WatchMemoryRule
	for _, rule := range state.WatchMemory {
		if rule.WatchID == watchID && (includeExpired || rule.active(now)) {
			rules = append(rules, rule)
		}
	}
	slices.SortFunc(rules, func(a, b WatchMemoryRule) int { return strings.Compare(a.ID, b.ID) })
	return rules
}

func watchPreferences(rules []WatchMemoryRule) []WatchMemoryRule {
	var preferences []WatchMemoryRule
	for _, rule := range rules {
		if rule.RuleKind == "preference" {
			preferences = append(preferences, rule)
		}
	}
	return preferences
}

func suppressWatchReport(report WatchReport, rules []WatchMemoryRule) bool {
	facts := report.FactsSnapshot
	for _, rule := range rules {
		if rule.RuleKind != "suppress_target" {
			continue
		}
		pattern := strings.ToLower(rule.TargetPattern)
		if report.BatchID == "" {
			if watchFactContains(facts, pattern) {
				return true
			}
			continue
		}
		if watchFactContains(facts["target_key"], pattern) || watchFactContains(facts["event_facts"], pattern) {
			return true
		}
		items, _ := facts["items"].(map[string]WatchBatchItem)
		for key, item := range items {
			if item.Status == "failed" && (watchFactContains(key, pattern) || watchFactContains(item.Facts, pattern)) {
				return true
			}
		}
	}
	return false
}

func watchFactContains(value any, pattern string) bool {
	switch fact := value.(type) {
	case string:
		return strings.Contains(strings.ToLower(fact), pattern)
	case map[string]any:
		for field, value := range fact {
			if field == "failed_items" {
				items, _ := value.(map[string]any)
				for key := range items {
					if strings.Contains(strings.ToLower(key), pattern) {
						return true
					}
				}
			}
			if watchFactContains(value, pattern) {
				return true
			}
		}
	case []any:
		for _, value := range fact {
			if watchFactContains(value, pattern) {
				return true
			}
		}
	}
	return false
}

func (s *service) putWatchMemory(watch Watch, rule WatchMemoryRule, actor string) (WatchMemoryRule, error) {
	rule.TargetPattern, rule.Note = strings.TrimSpace(rule.TargetPattern), strings.TrimSpace(rule.Note)
	switch rule.RuleKind {
	case "suppress_target":
		if rule.TargetPattern == "" {
			return WatchMemoryRule{}, fault(400, "临时静默规则需要 target_pattern。")
		}
	case "preference":
		if rule.Note == "" {
			return WatchMemoryRule{}, fault(400, "偏好规则需要 note。")
		}
	default:
		return WatchMemoryRule{}, fault(400, "rule_kind 无效。")
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	rule.WatchID = watch.ID
	now := time.Now().UTC()
	current := s.store.states[watch.TenantID]
	if rule.ID == "" {
		rule.ID, rule.CreatedBy, rule.CreatedAt = rand.Text(), actor, now
	} else {
		previous, exists := current.WatchMemory[rule.ID]
		if !exists || previous.WatchID != watch.ID {
			return WatchMemoryRule{}, fault(404, "观察记忆规则不存在。")
		}
		rule.CreatedBy, rule.CreatedAt = previous.CreatedBy, previous.CreatedAt
	}
	rule.UpdatedAt = now
	err := s.store.change(watch.TenantID, func(next *tenantState) error {
		if next.WatchMemory == nil {
			next.WatchMemory = map[string]WatchMemoryRule{}
		}
		next.WatchMemory[rule.ID] = rule
		return nil
	})
	return rule, err
}

func (s *service) deleteWatchMemory(watch Watch, ruleID string) error {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	rule, exists := s.store.states[watch.TenantID].WatchMemory[ruleID]
	if !exists || rule.WatchID != watch.ID {
		return fault(404, "观察记忆规则不存在。")
	}
	return s.store.change(watch.TenantID, func(next *tenantState) error {
		delete(next.WatchMemory, ruleID)
		return nil
	})
}

type WatchAuditEntry struct {
	ID         string    `json:"id,omitempty"`
	WatchID    string    `json:"watch_id,omitempty"`
	EventID    string    `json:"event_id,omitempty"`
	BatchID    string    `json:"batch_id,omitempty"`
	ReportID   string    `json:"report_id,omitempty"`
	Stage      string    `json:"stage,omitempty"`
	Detail     string    `json:"detail,omitempty"`
	OccurredAt time.Time `json:"occurred_at,omitempty,omitzero"`
}

const watchAuditLimit = 2000

func (state *tenantState) addWatchAudit(entry WatchAuditEntry) {
	entry.ID = rand.Text()
	state.WatchAudit = append(state.WatchAudit, entry)
	if extra := len(state.WatchAudit) - watchAuditLimit; extra > 0 {
		state.WatchAudit = state.WatchAudit[extra:]
	}
}

func (state *tenantState) auditWatchReport(report WatchReport, stage, detail string, now time.Time) {
	state.addWatchAudit(WatchAuditEntry{WatchID: report.WatchID, EventID: report.EventID, BatchID: report.BatchID,
		ReportID: report.ID, Stage: stage, Detail: detail, OccurredAt: now})
}

func (state *tenantState) auditWatchBatchClose(batch WatchBatch, eventID string, now time.Time) {
	state.addWatchAudit(WatchAuditEntry{WatchID: batch.WatchID, EventID: eventID, BatchID: batch.ID,
		Stage: "batch_closed", Detail: batch.CloseState, OccurredAt: now})
}

func (entry WatchAuditEntry) relatesTo(report WatchReport) bool {
	if entry.WatchID != report.WatchID {
		return false
	}
	if entry.ReportID != "" {
		return entry.ReportID == report.ID
	}
	return (report.BatchID != "" && entry.BatchID == report.BatchID) || (report.EventID != "" && entry.EventID == report.EventID)
}

type mcpWatchUpdateInput struct {
	mcpWatchTargetInput
	NotifyPolicy        *WatchNotifyPolicy `json:"notify_policy,omitempty" jsonschema:"Replace the notification policy. Pass null to clear it."`
	TriggerRule         *WatchTriggerRule  `json:"trigger_rule,omitempty" jsonschema:"Replace the trigger rule. Pass null to clear it."`
	DailyWakeBudget     *int               `json:"daily_wake_budget,omitempty" jsonschema:"Zero removes the daily wakeup limit."`
	TTLExpiresAt        *time.Time         `json:"ttl_expires_at,omitempty"`
	BatchMaxWaitSeconds *int               `json:"batch_max_wait_seconds,omitempty" jsonschema:"Applies to newly opened batches."`
	replaceNotifyPolicy bool
	replaceTriggerRule  bool
}

func (in *mcpWatchUpdateInput) UnmarshalJSON(data []byte) error {
	type updateFields mcpWatchUpdateInput
	wire := struct {
		*updateFields
		NotifyPolicy json.RawMessage `json:"notify_policy"`
		TriggerRule  json.RawMessage `json:"trigger_rule"`
	}{updateFields: (*updateFields)(in)}
	if err := json.Unmarshal(data, &wire); err != nil {
		return err
	}
	in.replaceNotifyPolicy = wire.NotifyPolicy != nil
	if in.replaceNotifyPolicy {
		if err := json.Unmarshal(wire.NotifyPolicy, &in.NotifyPolicy); err != nil {
			return err
		}
	}
	in.replaceTriggerRule = wire.TriggerRule != nil
	if in.replaceTriggerRule {
		return json.Unmarshal(wire.TriggerRule, &in.TriggerRule)
	}
	return nil
}

type mcpWatchMemoryListInput struct {
	mcpWatchTargetInput
	IncludeExpired bool `json:"include_expired,omitempty"`
}

type mcpWatchMemoryPutInput struct {
	mcpWatchTargetInput
	RuleID        string     `json:"rule_id,omitempty" jsonschema:"Existing rule ID to replace. Omit to create a rule."`
	RuleKind      string     `json:"rule_kind" jsonschema:"suppress_target or preference."`
	TargetPattern string     `json:"target_pattern,omitempty" jsonschema:"Case-insensitive substring for suppress_target."`
	Note          string     `json:"note,omitempty" jsonschema:"Context to pass on for a preference."`
	ExpiresAt     *time.Time `json:"expires_at,omitempty"`
}

type mcpWatchMemoryDeleteInput struct {
	mcpWatchTargetInput
	RuleID string `json:"rule_id"`
}

type mcpWatchAuditInput struct {
	mcpWatchListInput
	WatchID  string `json:"watch_id,omitempty"`
	ReportID string `json:"report_id,omitempty" jsonschema:"Include the report and its related event and batch stages."`
}

func (s *service) addWatchMemoryTools(server *mcp.Server, id mcpIdentity) {
	addAutomationTool(server, "watch_update", "Update an active or paused Watch's trigger rule, policy, wakeup budget, TTL or batch wait.", false, false, false,
		func(_ context.Context, in mcpWatchUpdateInput) (any, error) {
			watch, err := s.mcpWatchTarget(id, in.mcpWatchTargetInput, true)
			if err != nil {
				return nil, err
			}
			updated, err := s.updateWatch(watch.TenantID, watch.ID, in)
			return watchForMCP(updated), err
		})
	addAutomationTool(server, "watch_memory_list", "List rules for a visible Watch. Set include_expired to include former rules.", true, true, false,
		func(_ context.Context, in mcpWatchMemoryListInput) (any, error) {
			watch, err := s.mcpWatchTarget(id, in.mcpWatchTargetInput, false)
			if err != nil {
				return nil, err
			}
			s.store.mu.Lock()
			defer s.store.mu.Unlock()
			rules := s.store.states[watch.TenantID].watchMemoryRules(watch.ID, time.Now().UTC(), in.IncludeExpired)
			if rules == nil {
				rules = []WatchMemoryRule{}
			}
			return map[string]any{"items": rules}, nil
		})
	addAutomationTool(server, "watch_memory_put", "Create or replace a temporary silence or preference rule for a managed Watch.", false, false, false,
		func(_ context.Context, in mcpWatchMemoryPutInput) (any, error) {
			watch, err := s.mcpWatchTarget(id, in.mcpWatchTargetInput, true)
			if err != nil {
				return nil, err
			}
			caller := s.watchCaller(id, in.watchClaims, watch.TenantID)
			return s.putWatchMemory(watch, WatchMemoryRule{ID: in.RuleID, RuleKind: in.RuleKind,
				TargetPattern: in.TargetPattern, Note: in.Note, ExpiresAt: in.ExpiresAt}, caller.actor)
		})
	addAutomationTool(server, "watch_memory_delete", "Delete a memory rule from a managed Watch.", false, true, true,
		func(_ context.Context, in mcpWatchMemoryDeleteInput) (any, error) {
			watch, err := s.mcpWatchTarget(id, in.mcpWatchTargetInput, true)
			if err != nil {
				return nil, err
			}
			return map[string]string{"id": in.RuleID}, s.deleteWatchMemory(watch, in.RuleID)
		})
	addAutomationTool(server, "watch_audit_list", "List the most recent audit entries for visible Watches. Optionally filter by Watch or report.", true, true, false,
		func(_ context.Context, in mcpWatchAuditInput) (any, error) { return s.mcpListWatchAudit(id, in) })
}

func (s *service) updateWatch(tenant, id string, update mcpWatchUpdateInput) (Watch, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	state, err := s.watchState(tenant, now)
	if err != nil {
		return Watch{}, err
	}
	watch, exists := state.Watches[id]
	if !exists {
		return Watch{}, fault(404, "观察任务不存在。")
	}
	if watch.Status == "expired" || watch.Status == "stopped" {
		return Watch{}, fault(409, "观察任务已结束。")
	}
	replacePolicy := update.replaceNotifyPolicy || update.NotifyPolicy != nil
	if replacePolicy {
		watch.NotifyPolicy = update.NotifyPolicy
	}
	replaceRule := update.replaceTriggerRule || update.TriggerRule != nil
	if replaceRule {
		watch.TriggerRule = update.TriggerRule
	}
	if update.DailyWakeBudget != nil {
		watch.DailyWakeBudget = *update.DailyWakeBudget
	}
	if update.TTLExpiresAt != nil {
		if !update.TTLExpiresAt.After(now) {
			return Watch{}, fault(400, "观察任务 ttl_expires_at 必须晚于当前时间。")
		}
		watch.TTLExpiresAt = *update.TTLExpiresAt
	}
	if update.BatchMaxWaitSeconds != nil {
		watch.BatchMaxWaitSeconds = *update.BatchMaxWaitSeconds
	}
	if err := validateWatchSettings(watch); err != nil {
		return Watch{}, err
	}
	if !replacePolicy && !replaceRule && update.DailyWakeBudget == nil && update.TTLExpiresAt == nil && update.BatchMaxWaitSeconds == nil {
		return watch, nil
	}
	watch.UpdatedAt = now
	err = s.store.change(tenant, func(next *tenantState) error {
		next.Watches[id] = watch
		if replaceRule {
			next.updateWatchSnapshots(watch)
		}
		if counter, exists := next.WatchWakeCounters[id]; exists {
			if day := watch.wakeDay(now); counter.Day != day {
				counter = WatchWakeCounter{Day: day}
			} else if watch.DailyWakeBudget == 0 || counter.Count < watch.DailyWakeBudget {
				counter.Tripped = false
			}
			next.WatchWakeCounters[id] = counter
		}
		return nil
	})
	return watch, err
}

func (s *service) mcpListWatchAudit(id mcpIdentity, in mcpWatchAuditInput) (any, error) {
	tenants, err := s.mcpTenants(in.TenantID)
	if err != nil {
		return nil, err
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	items := []WatchAuditEntry{}
	for _, tenant := range tenants {
		state, err := s.watchState(tenant.ID, now)
		if err != nil {
			return nil, err
		}
		caller := s.watchCaller(id, in.watchClaims, tenant.ID)
		if watch, exists := state.Watches[in.WatchID]; exists && !caller.canRead(watch.Scope, watch.OwnerID) {
			return nil, fault(403, "此调用方无权查看观察审计。")
		}
		var report WatchReport
		if in.ReportID != "" {
			report = state.WatchReports[in.ReportID]
			if report.ID == "" {
				continue
			}
			watch := state.Watches[report.WatchID]
			if !caller.canRead(watch.Scope, watch.OwnerID) {
				return nil, fault(403, "此调用方无权查看观察审计。")
			}
		}
		for _, entry := range slices.Backward(state.WatchAudit) {
			watch := state.Watches[entry.WatchID]
			if (in.WatchID == "" || in.WatchID == entry.WatchID) && (report.ID == "" || entry.relatesTo(report)) &&
				caller.canRead(watch.Scope, watch.OwnerID) {
				items = append(items, entry)
			}
		}
	}
	// Keep reverse insertion order for stages stamped by the same transaction.
	slices.SortStableFunc(items, func(a, b WatchAuditEntry) int { return b.OccurredAt.Compare(a.OccurredAt) })
	return mcpPage(items, in.Offset, in.Limit)
}
