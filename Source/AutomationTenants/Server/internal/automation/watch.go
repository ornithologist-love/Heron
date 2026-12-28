package automation

import (
	"context"
	"crypto/rand"
	"log"
	"math"
	"slices"
	"strings"
	"time"
)

type Watch struct {
	ID                  string             `json:"id"`
	TenantID            string             `json:"tenant_id"`
	OwnerID             string             `json:"owner_id"`
	Scope               string             `json:"scope"`
	SensorType          string             `json:"sensor_type"`
	TargetSpec          map[string]any     `json:"target_spec"`
	Watermark           string             `json:"watermark"`
	TriggerKind         string             `json:"trigger_kind"`
	TriggerRule         *WatchTriggerRule  `json:"trigger_rule,omitempty"`
	BatchMaxWaitSeconds int                `json:"batch_max_wait_seconds"`
	Route               WatchRoute         `json:"route"`
	NotifyPolicy        *WatchNotifyPolicy `json:"notify_policy,omitempty"`
	DailyWakeBudget     int                `json:"daily_wake_budget,omitempty"`
	Status              string             `json:"status"`
	TTLExpiresAt        time.Time          `json:"ttl_expires_at"`
	CreatedAt           time.Time          `json:"created_at"`
	UpdatedAt           time.Time          `json:"updated_at"`
}

type WatchRoute struct {
	ChannelType     string `json:"channel_type"`
	BotRole         string `json:"bot_role"`
	TargetChatRef   string `json:"target_chat_ref"`
	EntryMode       string `json:"entry_mode,omitempty"`
	CardTag         string `json:"card_tag,omitempty"`
	FallbackWebhook string `json:"fallback_webhook,omitempty"`
}

type WatchEvidenceRef struct {
	Kind  string `json:"kind"`
	Label string `json:"label,omitempty"`
	URL   string `json:"url,omitempty"`
	Ref   string `json:"ref,omitempty"`
}

type WatchEvent struct {
	EventID            string             `json:"event_id"`
	WatchID            string             `json:"watch_id"`
	OccurredAt         time.Time          `json:"occurred_at"`
	EventKind          string             `json:"event_kind"`
	BatchKey           string             `json:"batch_key,omitempty"`
	BatchExpectedItems int                `json:"batch_expected_items,omitempty"`
	ItemKey            string             `json:"item_key,omitempty"`
	ItemStatus         string             `json:"item_status,omitempty"`
	Aborted            bool               `json:"aborted,omitempty"`
	Watermark          string             `json:"watermark,omitempty"`
	Facts              map[string]any     `json:"facts,omitempty"`
	EvidenceRefs       []WatchEvidenceRef `json:"evidence_refs,omitempty"`
}

type WatchBatch struct {
	ID             string                    `json:"id"`
	WatchID        string                    `json:"watch_id"`
	BatchKey       string                    `json:"batch_key"`
	ExpectedItems  int                       `json:"expected_items"`
	Items          map[string]WatchBatchItem `json:"items"`
	CloseRequested bool                      `json:"close_requested,omitempty"`
	CloseState     string                    `json:"close_state"`
	OpenedAt       time.Time                 `json:"opened_at"`
	DeadlineAt     time.Time                 `json:"deadline_at"`
	ClosedAt       *time.Time                `json:"closed_at,omitempty"`
	UpdatedAt      time.Time                 `json:"updated_at"`
}

type WatchBatchItem struct {
	Status       string             `json:"status"`
	EventID      string             `json:"event_id"`
	OccurredAt   time.Time          `json:"occurred_at"`
	Facts        map[string]any     `json:"facts,omitempty"`
	EvidenceRefs []WatchEvidenceRef `json:"evidence_refs,omitempty"`
}

type WatchReport struct {
	ID                string               `json:"id"`
	WatchID           string               `json:"watch_id"`
	EventID           string               `json:"event_id,omitempty"`
	BatchID           string               `json:"batch_id,omitempty"`
	Kind              string               `json:"kind"`
	FactsSnapshot     map[string]any       `json:"facts_snapshot"`
	EvidenceRefs      []WatchEvidenceRef   `json:"evidence_refs,omitempty"`
	BaselineDiff      *WatchBaselineDiff   `json:"baseline_diff,omitempty"`
	TransitionDiff    *WatchTransitionDiff `json:"transition_diff,omitempty"`
	SuppressedReason  string               `json:"suppressed_reason,omitempty"`
	ExternalMessageID string               `json:"external_message_id,omitempty"`
	DeliveredAt       *time.Time           `json:"delivered_at,omitempty"`
	CreatedAt         time.Time            `json:"created_at"`
}

type watchTarget struct {
	WatchID             string         `json:"watch_id"`
	TenantID            string         `json:"tenant_id"`
	TargetSpec          map[string]any `json:"target_spec"`
	Watermark           string         `json:"watermark"`
	BatchMaxWaitSeconds int            `json:"batch_max_wait_seconds"`
}

type watchEventReceipt struct {
	Duplicate bool `json:"duplicate"`
}

const (
	watchSeenEventLimit = 2000
	batchOpen           = "open"
	batchComplete       = "closed_complete"
	batchPartialTimeout = "closed_partial_timeout"
	batchAborted        = "closed_aborted"
)

func (s *service) createWatch(watch Watch) (Watch, error) {
	if strings.TrimSpace(watch.OwnerID) == "" || strings.TrimSpace(watch.SensorType) == "" || watch.TargetSpec == nil {
		return Watch{}, fault(400, "观察任务需要 owner_id、sensor_type 和 target_spec。")
	}
	if watch.Scope != "team_group" && watch.Scope != "personal" {
		return Watch{}, fault(400, "观察任务 scope 无效。")
	}
	switch watch.TriggerKind {
	case "terminal_batch", "state_transition", "threshold":
	default:
		return Watch{}, fault(400, "观察任务 trigger_kind 无效。")
	}
	switch watch.Route.EntryMode {
	case "", "dedicated_bot", "shared_hub":
	default:
		return Watch{}, fault(400, "观察任务 route.entry_mode 无效。")
	}
	if watch.Route.FallbackWebhook != "" && !validWebhookURL(watch.Route.FallbackWebhook) {
		return Watch{}, fault(400, "fallback_webhook 必须是不含用户信息的 HTTP(S) 地址。")
	}
	if err := validateWatchSettings(watch); err != nil {
		return Watch{}, err
	}

	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	if !watch.TTLExpiresAt.After(now) {
		return Watch{}, fault(400, "观察任务 ttl_expires_at 必须晚于当前时间。")
	}
	if _, err := s.watchState(watch.TenantID, now); err != nil {
		return Watch{}, err
	}
	watch.ID, watch.Status = rand.Text(), "active"
	watch.CreatedAt, watch.UpdatedAt = now, now
	err := s.store.change(watch.TenantID, func(state *tenantState) error {
		if state.Watches == nil {
			state.Watches = map[string]Watch{}
		}
		state.Watches[watch.ID] = watch
		return nil
	})
	if err != nil {
		return Watch{}, err
	}
	return watch, nil
}

func validateWatchSettings(watch Watch) error {
	if watch.BatchMaxWaitSeconds < 0 || int64(watch.BatchMaxWaitSeconds) > math.MaxInt64/int64(time.Second) ||
		(watch.TriggerKind == "terminal_batch" && watch.BatchMaxWaitSeconds == 0) {
		return fault(400, "观察任务 batch_max_wait_seconds 无效。")
	}
	if err := validateWatchTriggerRule(watch); err != nil {
		return err
	}
	return validateWatchPolicy(watch)
}

func (s *service) getWatch(tenant, id string) (Watch, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	state, err := s.watchState(tenant, time.Now().UTC())
	if err != nil {
		return Watch{}, err
	}
	watch, exists := state.Watches[id]
	if !exists {
		return Watch{}, fault(404, "观察任务不存在。")
	}
	return watch, nil
}

func (s *service) listWatches(tenant string) ([]Watch, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	state, err := s.watchState(tenant, time.Now().UTC())
	if err != nil {
		return nil, err
	}
	result := []Watch{}
	for _, watch := range state.Watches {
		result = append(result, watch)
	}
	slices.SortFunc(result, func(a, b Watch) int { return strings.Compare(a.ID, b.ID) })
	return result, nil
}

func (s *service) pauseWatch(tenant, id string) (Watch, error) {
	return s.setWatchStatus(tenant, id, "paused")
}

func (s *service) resumeWatch(tenant, id string) (Watch, error) {
	return s.setWatchStatus(tenant, id, "active")
}

func (s *service) stopWatch(tenant, id string) (Watch, error) {
	return s.setWatchStatus(tenant, id, "stopped")
}

func (s *service) setWatchStatus(tenant, id, status string) (Watch, error) {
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
	if watch.Status == status {
		return watch, nil
	}
	if watch.Status == "expired" || watch.Status == "stopped" {
		return Watch{}, fault(409, "观察任务已结束。")
	}
	if status == "active" && !now.Before(watch.TTLExpiresAt) {
		status = "expired"
	}
	watch.Status, watch.UpdatedAt = status, now
	err = s.store.change(tenant, func(state *tenantState) error {
		state.Watches[id] = watch
		return nil
	})
	if err != nil {
		return Watch{}, err
	}
	return watch, nil
}

func (s *service) watchTargets(sensor, tenant string) (map[string][]watchTarget, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	if tenant != "" && s.store.states[tenant] == nil {
		return nil, fault(404, "租户不存在。")
	}
	targets := []watchTarget{}
	for id := range s.store.states {
		if tenant != "" && id != tenant {
			continue
		}
		state, err := s.watchState(id, now)
		if err != nil {
			return nil, err
		}
		for _, watch := range state.Watches {
			if watch.Status == "active" && watch.SensorType == sensor {
				targets = append(targets, watchTarget{
					WatchID: watch.ID, TenantID: id, TargetSpec: watch.TargetSpec,
					Watermark: watch.Watermark, BatchMaxWaitSeconds: watch.BatchMaxWaitSeconds,
				})
			}
		}
	}
	slices.SortFunc(targets, func(a, b watchTarget) int { return strings.Compare(a.WatchID, b.WatchID) })
	return map[string][]watchTarget{"targets": targets}, nil
}

func validateWatchEvent(event WatchEvent) error {
	if strings.TrimSpace(event.EventID) == "" || strings.TrimSpace(event.WatchID) == "" || event.OccurredAt.IsZero() {
		return fault(400, "观察事件需要 event_id、watch_id 和 occurred_at。")
	}
	switch event.EventKind {
	case "run_finished", "state_changed", "batch_item", "batch_closed":
	default:
		return fault(400, "观察事件 event_kind 无效。")
	}
	if (event.BatchKey == "" && (event.EventKind == "batch_item" || event.EventKind == "batch_closed" ||
		event.ItemKey != "" || event.BatchExpectedItems != 0)) || event.BatchExpectedItems < 0 {
		return fault(400, "观察事件批次信息无效。")
	}
	if (event.EventKind == "batch_item" && event.ItemKey == "" && !event.Aborted) ||
		(event.ItemKey != "" && event.ItemStatus != "running" && !terminalWatchItem(event.ItemStatus)) ||
		(event.ItemKey == "" && event.ItemStatus != "") {
		return fault(400, "观察事件成员信息无效。")
	}
	return nil
}

func (s *service) ingestWatchEvent(tenant string, event WatchEvent) (watchEventReceipt, error) {
	if err := validateWatchEvent(event); err != nil {
		return watchEventReceipt{}, err
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	if tenant == "" {
		for id, state := range s.store.states {
			if _, exists := state.Watches[event.WatchID]; exists {
				tenant = id
				break
			}
		}
	}
	if s.store.states[tenant] == nil {
		return watchEventReceipt{}, fault(404, "观察任务不存在。")
	}
	state, err := s.watchState(tenant, now)
	if err != nil {
		return watchEventReceipt{}, err
	}
	watch, exists := state.Watches[event.WatchID]
	if !exists {
		return watchEventReceipt{}, fault(404, "观察任务不存在。")
	}
	audit := WatchAuditEntry{WatchID: watch.ID, EventID: event.EventID, BatchID: event.batchID(),
		Detail: event.EventKind, OccurredAt: now}
	if _, seen := state.WatchSeenEvents[event.EventID]; seen {
		audit.Stage = "event_duplicate"
		err := s.store.change(tenant, func(next *tenantState) error {
			next.addWatchAudit(audit)
			return nil
		})
		return watchEventReceipt{Duplicate: true}, err
	}
	if watch.Status != "active" {
		return watchEventReceipt{}, fault(409, "观察任务未启用。")
	}
	if event.BatchKey != "" && watch.BatchMaxWaitSeconds == 0 {
		return watchEventReceipt{}, fault(400, "观察任务需要设置批次等待时间。")
	}
	err = s.store.change(tenant, func(next *tenantState) error {
		next.rememberWatchEvent(event.EventID, now)
		audit.Stage = "event_received"
		next.addWatchAudit(audit)
		if event.Watermark != "" {
			watch.Watermark, watch.UpdatedAt = event.Watermark, now
			next.Watches[watch.ID] = watch
		}
		if event.BatchKey == "" {
			report := WatchReport{WatchID: watch.ID, EventID: event.EventID, Kind: "event",
				FactsSnapshot: event.Facts, EvidenceRefs: event.EvidenceRefs, CreatedAt: now}
			if reason := next.applyWatchTrigger(watch, &report); reason != "" {
				audit.Stage, audit.Detail = "policy_suppressed", reason
				next.addWatchAudit(audit)
			} else {
				s.store.addWatchReport(next, report, event.Aborted)
			}
		} else {
			s.store.applyWatchBatchEvent(next, watch, event, now)
		}
		return nil
	})
	return watchEventReceipt{}, err
}

func (event WatchEvent) batchID() string {
	if event.BatchKey == "" {
		return ""
	}
	return event.WatchID + ":" + event.BatchKey
}

func (state *tenantState) rememberWatchEvent(id string, now time.Time) {
	if state.WatchSeenEvents == nil {
		state.WatchSeenEvents = map[string]time.Time{}
	}
	for len(state.WatchSeenEvents) >= watchSeenEventLimit {
		var oldestID string
		var oldest time.Time
		for id, seen := range state.WatchSeenEvents {
			if oldestID == "" || seen.Before(oldest) || (seen.Equal(oldest) && id < oldestID) {
				oldestID, oldest = id, seen
			}
		}
		delete(state.WatchSeenEvents, oldestID)
	}
	state.WatchSeenEvents[id] = now
}

func terminalWatchItem(status string) bool {
	return status == "succeeded" || status == "failed" || status == "aborted"
}

func (batch WatchBatch) readyToClose() bool {
	if !batch.CloseRequested && (batch.ExpectedItems == 0 || len(batch.Items) < batch.ExpectedItems) {
		return false
	}
	for _, item := range batch.Items {
		if !terminalWatchItem(item.Status) {
			return false
		}
	}
	return true
}

func (s *store) applyWatchBatchEvent(state *tenantState, watch Watch, event WatchEvent, now time.Time) {
	id := event.batchID()
	batch, exists := state.WatchBatches[id]
	if !exists {
		batch = WatchBatch{ID: id, WatchID: watch.ID, BatchKey: event.BatchKey, Items: map[string]WatchBatchItem{},
			CloseState: batchOpen, OpenedAt: now, DeadlineAt: now.Add(time.Duration(watch.BatchMaxWaitSeconds) * time.Second)}
		if state.WatchBatches == nil {
			state.WatchBatches = map[string]WatchBatch{}
		}
	}
	if batch.CloseState == batchComplete || batch.CloseState == batchAborted {
		return
	}
	batch.ExpectedItems = max(batch.ExpectedItems, event.BatchExpectedItems)
	batch.CloseRequested = batch.CloseRequested || event.EventKind == "batch_closed"
	batch.UpdatedAt = now
	newTerminal := false
	if previous := batch.Items[event.ItemKey]; event.ItemKey != "" && !terminalWatchItem(previous.Status) {
		batch.Items[event.ItemKey] = WatchBatchItem{Status: event.ItemStatus, EventID: event.EventID,
			OccurredAt: event.OccurredAt, Facts: event.Facts, EvidenceRefs: event.EvidenceRefs}
		newTerminal = terminalWatchItem(event.ItemStatus)
	}

	previousCloseState := batch.CloseState
	var reportKind string
	switch {
	case event.Aborted:
		batch.CloseState, batch.ClosedAt = batchAborted, &now
		reportKind = "aborted"
	case batch.CloseState == batchOpen && batch.readyToClose():
		batch.CloseState, batch.ClosedAt = batchComplete, &now
		reportKind = "complete"
	case batch.CloseState == batchPartialTimeout:
		if batch.readyToClose() {
			batch.CloseState, batch.ClosedAt = batchComplete, &now
		}
		if newTerminal {
			reportKind = "incremental"
		}
	}
	state.WatchBatches[id] = batch
	if previousCloseState != batch.CloseState {
		state.auditWatchBatchClose(batch, event.EventID, now)
	}
	if reportKind != "" {
		s.addWatchBatchReport(state, batch, event, reportKind, now)
	}
}

func (s *store) addWatchReport(state *tenantState, report WatchReport, aborted bool) {
	if state.WatchReports == nil {
		state.WatchReports = map[string]WatchReport{}
	}
	report.ID = rand.Text()
	watch := state.Watches[report.WatchID]
	var hooks []watchHookConfig
	for _, hook := range s.watchHooks[state.TenantID] {
		if hook.matchesWatch(watch.Route) {
			hooks = append(hooks, hook)
		}
	}
	rules := state.watchMemoryRules(watch.ID, report.CreatedAt, false)
	state.applyWatchPolicy(watch, &report, aborted, len(hooks) > 0, rules)
	state.WatchReports[report.ID] = report
	state.auditWatchReport(report, "report_created", report.Kind, report.CreatedAt)
	if report.SuppressedReason != "" {
		state.auditWatchReport(report, "policy_suppressed", report.SuppressedReason, report.CreatedAt)
	} else {
		state.queueWatchReport(watch.Route, report, hooks, watchPreferences(rules))
	}
}

func (s *store) addWatchBatchReport(state *tenantState, batch WatchBatch, event WatchEvent, kind string, now time.Time) {
	facts := map[string]any{
		"batch_key": batch.BatchKey, "expected_items": batch.ExpectedItems, "items": batch.Items, "close_state": batch.CloseState,
	}
	if event.ItemKey != "" {
		facts["item_key"] = event.ItemKey
	}
	if event.Facts != nil {
		facts["event_facts"] = event.Facts
	}
	var evidence []WatchEvidenceRef
	keys := make([]string, 0, len(batch.Items))
	for key := range batch.Items {
		keys = append(keys, key)
	}
	slices.Sort(keys)
	for _, key := range keys {
		evidence = append(evidence, batch.Items[key].EvidenceRefs...)
	}
	if event.ItemKey == "" || batch.Items[event.ItemKey].EventID != event.EventID {
		evidence = append(evidence, event.EvidenceRefs...)
	}
	s.addWatchReport(state, WatchReport{WatchID: batch.WatchID, EventID: event.EventID, BatchID: batch.ID,
		Kind: kind, FactsSnapshot: facts, EvidenceRefs: evidence, CreatedAt: now}, false)
}

// The caller holds the store lock. A due closure and its report share one durable change.
func (s *service) watchState(tenant string, now time.Time) (*tenantState, error) {
	state := s.store.states[tenant]
	if state == nil {
		return nil, fault(404, "租户不存在。")
	}
	var expired, timedOut []string
	for id, watch := range state.Watches {
		if watch.Status == "active" && !now.Before(watch.TTLExpiresAt) {
			expired = append(expired, id)
		}
	}
	for id, batch := range state.WatchBatches {
		if batch.CloseState == batchOpen && !now.Before(batch.DeadlineAt) {
			timedOut = append(timedOut, id)
		}
	}
	digests, resetBudgets := state.dueWatchPolicies(now)
	if len(expired) == 0 && len(timedOut) == 0 && len(digests) == 0 && len(resetBudgets) == 0 {
		return state, nil
	}
	err := s.store.change(tenant, func(next *tenantState) error {
		for _, id := range resetBudgets {
			next.WatchWakeCounters[id] = WatchWakeCounter{Day: next.Watches[id].wakeDay(now)}
		}
		for _, id := range digests {
			s.store.flushWatchDigest(next, id, now)
		}
		for _, id := range expired {
			watch := next.Watches[id]
			watch.Status, watch.UpdatedAt = "expired", now
			next.Watches[id] = watch
		}
		for _, id := range timedOut {
			batch := next.WatchBatches[id]
			batch.CloseState, batch.ClosedAt, batch.UpdatedAt = batchPartialTimeout, &now, now
			next.WatchBatches[id] = batch
			next.auditWatchBatchClose(batch, "", now)
			s.store.addWatchBatchReport(next, batch, WatchEvent{}, "partial_timeout", now)
		}
		return nil
	})
	return s.store.states[tenant], err
}

func (s *service) advanceWatchTimers(now time.Time) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	for tenant := range s.store.states {
		if _, err := s.watchState(tenant, now.UTC()); err != nil {
			log.Printf("Watch timer persistence failed: %T", err)
		}
	}
}

func (s *service) runWatchTimers(ctx context.Context) {
	ticker := time.NewTicker(15 * time.Second)
	defer ticker.Stop()
	for {
		s.advanceWatchTimers(time.Now())
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}
