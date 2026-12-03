package automation

import (
	"bytes"
	"context"
	"encoding/json"
	"log"
	"net/http"
	"slices"
	"strings"
	"time"
)

type watchHookConfig struct {
	eventHookConfig
	ChannelType string `json:"channel_type,omitempty"`
	BotRole     string `json:"bot_role,omitempty"`
}

type watchWakeup struct {
	DeliveryID     string               `json:"delivery_id"`
	TenantID       string               `json:"tenant_id"`
	WatchID        string               `json:"watch_id"`
	ReportID       string               `json:"report_id"`
	Route          WatchRoute           `json:"route"`
	Kind           string               `json:"kind"`
	FactsSnapshot  map[string]any       `json:"facts_snapshot"`
	EvidenceRefs   []WatchEvidenceRef   `json:"evidence_refs,omitempty"`
	BaselineDiff   *WatchBaselineDiff   `json:"baseline_diff,omitempty"`
	TransitionDiff *WatchTransitionDiff `json:"transition_diff,omitempty"`
	MemoryRules    []WatchMemoryRule    `json:"memory_rules,omitempty"`
}

type watchOutboxEntry struct {
	watchWakeup
	Hook          string    `json:"hook"`
	Attempts      int       `json:"attempts"`
	NextAttemptAt time.Time `json:"next_attempt_at"`
	FallbackSent  bool      `json:"fallback_sent,omitempty"`
}

const watchFallbackThreshold = 3

func (hook watchHookConfig) matchesWatch(route WatchRoute) bool {
	return (hook.ChannelType == "" || hook.ChannelType == route.ChannelType) &&
		(hook.BotRole == "" || hook.BotRole == route.BotRole)
}

// Called in the same state transaction that inserts the report.
func (state *tenantState) queueWatchReport(route WatchRoute, report WatchReport, hooks []watchHookConfig, preferences []WatchMemoryRule) {
	route.FallbackWebhook = ""
	for _, hook := range hooks {
		deliveryID := report.ID + "-" + hook.Name
		state.WatchOutbox = append(state.WatchOutbox, watchOutboxEntry{
			Hook: hook.Name, NextAttemptAt: report.CreatedAt, watchWakeup: watchWakeup{
				DeliveryID: deliveryID, TenantID: state.TenantID, WatchID: report.WatchID,
				ReportID: report.ID, Route: route, Kind: report.Kind, FactsSnapshot: report.FactsSnapshot,
				EvidenceRefs: report.EvidenceRefs, BaselineDiff: report.BaselineDiff,
				TransitionDiff: report.TransitionDiff, MemoryRules: preferences,
			},
		})
		state.auditWatchReport(report, "wakeup_queued", deliveryID, report.CreatedAt)
	}
}

func (s *service) dispatchWatchWakeups(ctx context.Context) {
	client := &http.Client{
		Timeout:       10 * time.Second,
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}
	ticker := time.NewTicker(5 * time.Second)
	defer ticker.Stop()
	for ctx.Err() == nil {
		for tenant := range s.store.watchHooks {
			s.deliverWatchTenant(ctx, client, tenant, time.Now().UTC())
		}
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		case <-s.store.watchWake:
		}
	}
}

func (s *service) deliverWatchTenant(ctx context.Context, client *http.Client, tenant string, now time.Time) {
	s.store.mu.Lock()
	var due []string
	for _, entry := range s.store.states[tenant].WatchOutbox {
		if !entry.NextAttemptAt.After(now) {
			due = append(due, entry.DeliveryID)
			if len(due) == eventBatch {
				break
			}
		}
	}
	s.store.mu.Unlock()
	for _, id := range due {
		if ctx.Err() != nil {
			return
		}
		s.deliverWatchEntry(ctx, client, tenant, id)
	}
}

func (s *service) deliverWatchEntry(ctx context.Context, client *http.Client, tenant, id string) {
	// Recheck the queue for each attempt. An ack can arrive while another POST is in flight.
	s.store.mu.Lock()
	state := s.store.states[tenant]
	queue := state.WatchOutbox
	index := slices.IndexFunc(queue, func(entry watchOutboxEntry) bool { return entry.DeliveryID == id })
	if index < 0 {
		s.store.mu.Unlock()
		return
	}
	entry := queue[index]
	entry.MemoryRules = watchPreferences(state.watchMemoryRules(entry.WatchID, time.Now().UTC(), false))
	s.store.mu.Unlock()
	hooks := s.store.watchHooks[tenant]
	hook := hooks[slices.IndexFunc(hooks, func(hook watchHookConfig) bool { return hook.Name == entry.Hook })]
	prefix := s.config.Protocol.WebhookHeaderPrefix
	delivered := postWatchJSON(ctx, client, hook.eventHookConfig, prefix, id, entry.watchWakeup)
	if ctx.Err() != nil {
		return
	}
	fallback, err := s.finishWatchAttempt(tenant, id, delivered, time.Now().UTC())
	if err != nil {
		log.Printf("Watch delivery: failed to persist result for %s: %T", id, err)
		return
	}
	if fallback != "" && !postWatchJSON(ctx, client, eventHookConfig{URL: fallback}, prefix, id, map[string]string{
		"type": "watch.delivery_failed", "delivery_id": id, "watch_id": entry.WatchID, "report_id": entry.ReportID,
		"message": "Watch wakeup delivery failed after repeated attempts.",
	}) {
		log.Printf("Watch delivery: fallback POST failed for %s", id)
	}
}

func (s *service) finishWatchAttempt(tenant, id string, delivered bool, now time.Time) (string, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	current := s.store.states[tenant]
	index := slices.IndexFunc(current.WatchOutbox, func(entry watchOutboxEntry) bool { return entry.DeliveryID == id })
	if index < 0 {
		return "", nil
	}
	var fallback string
	err := s.store.change(tenant, func(state *tenantState) error {
		if delivered {
			state.WatchOutbox = slices.Delete(state.WatchOutbox, index, index+1)
			return nil
		}
		entry := &state.WatchOutbox[index]
		entry.Attempts++
		wait := min(time.Duration(1<<min(entry.Attempts, 10))*5*time.Second, eventRetryCeiling)
		entry.NextAttemptAt = now.Add(wait)
		if entry.Attempts >= watchFallbackThreshold && !entry.FallbackSent {
			fallback = state.Watches[entry.WatchID].Route.FallbackWebhook
			// Claim the one fallback attempt before sending so a restart cannot repeat it.
			entry.FallbackSent = fallback != ""
			if entry.FallbackSent {
				state.auditWatchReport(state.WatchReports[entry.ReportID], "fallback_sent", entry.DeliveryID, now)
			}
		}
		return nil
	})
	return fallback, err
}

func postWatchJSON(ctx context.Context, client *http.Client, hook eventHookConfig, prefix, id string, payload any) bool {
	body, err := json.Marshal(payload)
	if err != nil {
		return false
	}
	request, err := http.NewRequestWithContext(ctx, http.MethodPost, hook.URL, bytes.NewReader(body))
	if err != nil {
		return false
	}
	request.Header.Set("Content-Type", "application/json; charset=utf-8")
	if hook.Secret != "" {
		signWebhook(request, hook.Secret, id, prefix, body)
	}
	response, err := client.Do(request)
	if err != nil {
		return false
	}
	response.Body.Close()
	return response.StatusCode >= 200 && response.StatusCode < 300
}

type watchSummary struct {
	ID         string `json:"id"`
	TenantID   string `json:"tenant_id"`
	OwnerID    string `json:"owner_id"`
	Scope      string `json:"scope"`
	SensorType string `json:"sensor_type"`
	Status     string `json:"status"`
}

type watchReportResult struct {
	Report WatchReport  `json:"report"`
	Watch  watchSummary `json:"watch"`
}

func (state *tenantState) watchReportResult(report WatchReport) watchReportResult {
	watch := state.Watches[report.WatchID]
	return watchReportResult{Report: report, Watch: watchSummary{
		ID: watch.ID, TenantID: watch.TenantID, OwnerID: watch.OwnerID, Scope: watch.Scope,
		SensorType: watch.SensorType, Status: watch.Status,
	}}
}

func (s *service) getWatchReport(tenant, reportID string) (watchReportResult, error) {
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	state, err := s.watchState(tenant, time.Now().UTC())
	if err != nil {
		return watchReportResult{}, err
	}
	if report, exists := state.WatchReports[reportID]; exists {
		return state.watchReportResult(report), nil
	}
	return watchReportResult{}, fault(404, "观察报告不存在。")
}

func (s *service) resolveWatchReportByMessage(tenant, externalMessageID string) (watchReportResult, error) {
	if !validExternalMessageID(externalMessageID) {
		return watchReportResult{}, fault(400, "external_message_id 无效。")
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	state, err := s.watchState(tenant, time.Now().UTC())
	if err != nil {
		return watchReportResult{}, err
	}
	for _, report := range state.WatchReports {
		if report.ExternalMessageID == externalMessageID {
			return state.watchReportResult(report), nil
		}
	}
	return watchReportResult{}, fault(404, "未找到该消息关联的观察报告。")
}

func validExternalMessageID(id string) bool {
	return strings.TrimSpace(id) != "" && clean(id, 512)
}

func (s *service) ackWatchReportDelivery(tenant, reportID, externalMessageID string) (WatchReport, error) {
	if !validExternalMessageID(externalMessageID) {
		return WatchReport{}, fault(400, "external_message_id 无效。")
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	state := s.store.states[tenant]
	if state == nil {
		return WatchReport{}, fault(404, "租户不存在。")
	}
	report, exists := state.WatchReports[reportID]
	if !exists {
		return WatchReport{}, fault(404, "观察报告不存在。")
	}
	if report.ExternalMessageID == externalMessageID {
		return report, nil
	}
	if report.ExternalMessageID != "" {
		return WatchReport{}, fault(409, "观察报告已有投递绑定。")
	}
	for _, other := range state.WatchReports {
		if other.ExternalMessageID == externalMessageID {
			return WatchReport{}, fault(409, "消息已关联其他观察报告。")
		}
	}
	now := time.Now().UTC()
	report.ExternalMessageID, report.DeliveredAt = externalMessageID, &now
	err := s.store.change(tenant, func(next *tenantState) error {
		next.WatchReports[reportID] = report
		next.WatchOutbox = slices.DeleteFunc(next.WatchOutbox, func(entry watchOutboxEntry) bool { return entry.ReportID == reportID })
		next.auditWatchReport(report, "delivery_acked", externalMessageID, now)
		return nil
	})
	return report, err
}
