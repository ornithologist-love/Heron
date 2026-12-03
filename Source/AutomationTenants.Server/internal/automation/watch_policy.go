package automation

import (
	"crypto/sha256"
	"encoding/hex"
	"math"
	"slices"
	"strings"
	"time"
)

type WatchNotifyPolicy struct {
	AllGreen        string           `json:"all_green,omitempty"`
	IgnoreAborted   *bool            `json:"ignore_aborted,omitempty"`
	QuietHours      *WatchQuietHours `json:"quiet_hours,omitempty"`
	ThrottleSeconds int              `json:"throttle_seconds,omitempty"`
}

type WatchQuietHours struct {
	Start                 string `json:"start,omitempty"`
	End                   string `json:"end,omitempty"`
	TimezoneOffsetMinutes int    `json:"timezone_offset_minutes,omitempty"`
}

type WatchBaseline struct {
	LastOutcome             string    `json:"last_outcome,omitempty"`
	LastFingerprint         string    `json:"last_fingerprint,omitempty"`
	ConsecutiveFailures     int       `json:"consecutive_failures,omitempty"`
	LastChangedAt           time.Time `json:"last_changed_at,omitempty,omitzero"`
	LastNotifiedAt          time.Time `json:"last_notified_at,omitempty,omitzero"`
	LastNotifiedFingerprint string    `json:"last_notified_fingerprint,omitempty"`
	SuppressedCount         int       `json:"suppressed_count,omitempty"`
}

type WatchBaselineDiff struct {
	Status              string `json:"status,omitempty"`
	ConsecutiveFailures int    `json:"consecutive_failures,omitempty"`
	SameRootCause       bool   `json:"same_root_cause,omitempty"`
	Fingerprint         string `json:"fingerprint,omitempty"`
	SuppressedCount     int    `json:"suppressed_count,omitempty"`
}

type WatchDeferredItem struct {
	ReportID string    `json:"report_id,omitempty"`
	Outcome  string    `json:"outcome,omitempty"`
	ReadyAt  time.Time `json:"ready_at,omitempty,omitzero"`
}

type WatchWakeCounter struct {
	Day     string `json:"day,omitempty"`
	Count   int    `json:"count,omitempty"`
	Tripped bool   `json:"tripped,omitempty"`
}

func validateWatchPolicy(watch Watch) error {
	if watch.DailyWakeBudget < 0 {
		return fault(400, "daily_wake_budget 必须为非负整数。")
	}
	policy := watch.NotifyPolicy
	if policy == nil {
		return nil
	}
	switch policy.AllGreen {
	case "", "always", "silent", "digest":
	default:
		return fault(400, "notify_policy.all_green 无效。")
	}
	if policy.ThrottleSeconds < 0 || int64(policy.ThrottleSeconds) > math.MaxInt64/int64(time.Second) {
		return fault(400, "notify_policy.throttle_seconds 无效。")
	}
	if quiet := policy.QuietHours; quiet != nil {
		if !scheduleTime.MatchString(quiet.Start) || !scheduleTime.MatchString(quiet.End) || quiet.Start == quiet.End {
			return fault(400, "quiet_hours 的 start 和 end 必须是不同的 HH:MM 时间。")
		}
		if quiet.TimezoneOffsetMinutes < -14*60 || quiet.TimezoneOffsetMinutes > 14*60 {
			return fault(400, "quiet_hours.timezone_offset_minutes 无效。")
		}
	}
	return nil
}

func (watch Watch) policyLocation() *time.Location {
	if watch.NotifyPolicy == nil || watch.NotifyPolicy.QuietHours == nil {
		return time.UTC
	}
	offset := watch.NotifyPolicy.QuietHours.TimezoneOffsetMinutes
	if offset == 0 {
		offset = 8 * 60
	}
	return time.FixedZone("", offset*60)
}

func (watch Watch) wakeDay(now time.Time) string {
	return now.In(watch.policyLocation()).Format(time.DateOnly)
}

func (watch Watch) inQuietHours(now time.Time) bool {
	if watch.NotifyPolicy == nil || watch.NotifyPolicy.QuietHours == nil {
		return false
	}
	quiet := watch.NotifyPolicy.QuietHours
	clock := now.In(watch.policyLocation()).Format("15:04")
	if quiet.Start < quiet.End {
		return quiet.Start <= clock && clock < quiet.End
	}
	return clock >= quiet.Start || clock < quiet.End
}

func (watch Watch) nextDigestAt(now time.Time) time.Time {
	local := now.In(watch.policyLocation())
	var hour, minute int
	if quiet := watch.NotifyPolicy.QuietHours; quiet != nil {
		end, _ := time.Parse("15:04", quiet.End)
		hour, minute = end.Hour(), end.Minute()
	}
	next := time.Date(local.Year(), local.Month(), local.Day(), hour, minute, 0, 0, local.Location())
	if !next.After(local) {
		next = next.AddDate(0, 0, 1)
	}
	return next.UTC()
}

func (state *tenantState) applyWatchPolicy(watch Watch, report *WatchReport, aborted, hasHooks bool, rules []WatchMemoryRule) {
	if report.Kind == "digest" {
		state.applyWakeBudget(watch, report, hasHooks)
		return
	}
	if suppressWatchReport(*report, rules) {
		report.SuppressedReason = "memory_suppressed"
	}
	if watch.NotifyPolicy == nil && watch.DailyWakeBudget == 0 {
		return
	}
	outcome, fingerprint, targetKey := watchReportOutcome(*report, aborted)
	key := watch.ID
	if targetKey != "" {
		key += ":" + targetKey
	}
	baseline := state.WatchBaselines[key]
	if outcome != "" {
		diff := baseline.observe(outcome, fingerprint, report.CreatedAt)
		report.BaselineDiff = &diff
	}

	if policy := watch.NotifyPolicy; policy != nil && report.SuppressedReason == "" {
		switch {
		case outcome == "aborted" && (policy.IgnoreAborted == nil || *policy.IgnoreAborted):
			report.SuppressedReason = "aborted_filtered"
		case outcome == "succeeded" && policy.AllGreen == "silent":
			report.SuppressedReason = "all_green_silent"
		case policy.ThrottleSeconds > 0 && report.BaselineDiff != nil && report.BaselineDiff.SameRootCause &&
			fingerprint == baseline.LastNotifiedFingerprint &&
			report.CreatedAt.Before(baseline.LastNotifiedAt.Add(time.Duration(policy.ThrottleSeconds)*time.Second)):
			baseline.SuppressedCount++
			report.SuppressedReason = "throttled_same_root_cause"
		case watch.inQuietHours(report.CreatedAt) || (outcome == "succeeded" && policy.AllGreen == "digest"):
			if state.WatchDeferred == nil {
				state.WatchDeferred = map[string][]WatchDeferredItem{}
			}
			state.WatchDeferred[watch.ID] = append(state.WatchDeferred[watch.ID], WatchDeferredItem{
				ReportID: report.ID, Outcome: outcome, ReadyAt: watch.nextDigestAt(report.CreatedAt),
			})
			report.SuppressedReason = "deferred_digest"
		}
	}
	if report.SuppressedReason == "" {
		state.applyWakeBudget(watch, report, hasHooks)
	}
	if outcome != "" {
		if hasHooks && report.SuppressedReason == "" {
			report.BaselineDiff.SuppressedCount = baseline.SuppressedCount
			baseline.SuppressedCount = 0
			baseline.LastNotifiedAt, baseline.LastNotifiedFingerprint = report.CreatedAt, fingerprint
		}
		if state.WatchBaselines == nil {
			state.WatchBaselines = map[string]WatchBaseline{}
		}
		state.WatchBaselines[key] = baseline
	}
}

func (baseline *WatchBaseline) observe(outcome, fingerprint string, now time.Time) WatchBaselineDiff {
	diff := WatchBaselineDiff{Fingerprint: fingerprint}
	switch outcome {
	case "failed":
		diff.Status = "first_failure"
		if baseline.LastOutcome == "failed" {
			diff.Status = "consecutive_failure"
			diff.SameRootCause = fingerprint != "" && fingerprint == baseline.LastFingerprint
		}
		baseline.ConsecutiveFailures++
	case "aborted":
		diff.Status = "aborted"
		baseline.ConsecutiveFailures = 0
	case "succeeded":
		diff.Status = "steady_ok"
		if baseline.LastOutcome == "failed" {
			diff.Status = "recovered"
		}
		baseline.ConsecutiveFailures = 0
	}
	diff.ConsecutiveFailures = baseline.ConsecutiveFailures
	if outcome != baseline.LastOutcome || fingerprint != baseline.LastFingerprint {
		baseline.LastChangedAt = now
	}
	baseline.LastOutcome, baseline.LastFingerprint = outcome, fingerprint
	return diff
}

func (state *tenantState) applyWakeBudget(watch Watch, report *WatchReport, hasHooks bool) {
	if watch.DailyWakeBudget == 0 || !hasHooks {
		return
	}
	day := watch.wakeDay(report.CreatedAt)
	counter := state.WatchWakeCounters[watch.ID]
	if counter.Day != day {
		counter = WatchWakeCounter{Day: day}
	}
	if counter.Count >= watch.DailyWakeBudget {
		counter.Tripped = true
		report.SuppressedReason = "wake_budget_exceeded"
	} else {
		counter.Count++
		counter.Tripped = false
	}
	if state.WatchWakeCounters == nil {
		state.WatchWakeCounters = map[string]WatchWakeCounter{}
	}
	state.WatchWakeCounters[watch.ID] = counter
}

func (state *tenantState) dueWatchPolicies(now time.Time) (digests, resetBudgets []string) {
	for id, items := range state.WatchDeferred {
		if len(items) > 0 && !now.Before(items[0].ReadyAt) && !state.Watches[id].inQuietHours(now) {
			digests = append(digests, id)
		}
	}
	for id, counter := range state.WatchWakeCounters {
		if counter.Day != state.Watches[id].wakeDay(now) {
			resetBudgets = append(resetBudgets, id)
		}
	}
	return digests, resetBudgets
}

func (s *store) flushWatchDigest(state *tenantState, watchID string, now time.Time) {
	deferred := state.WatchDeferred[watchID]
	delete(state.WatchDeferred, watchID)
	reports := make([]map[string]any, 0, len(deferred))
	counts := map[string]int{}
	seen := map[WatchEvidenceRef]bool{}
	var evidence []WatchEvidenceRef
	for _, item := range deferred {
		report := state.WatchReports[item.ReportID]
		outcome := item.Outcome
		if outcome == "" {
			outcome = "unknown"
		}
		counts[outcome]++
		summary := map[string]any{
			"report_id": report.ID, "kind": report.Kind, "outcome": outcome, "created_at": report.CreatedAt,
			"facts_snapshot": report.FactsSnapshot,
		}
		if report.BaselineDiff != nil {
			summary["baseline_diff"] = report.BaselineDiff
		}
		reports = append(reports, summary)
		for _, ref := range report.EvidenceRefs {
			if !seen[ref] {
				seen[ref] = true
				evidence = append(evidence, ref)
			}
		}
	}
	s.addWatchReport(state, WatchReport{
		WatchID: watchID, Kind: "digest", CreatedAt: now, EvidenceRefs: evidence,
		FactsSnapshot: map[string]any{"report_count": len(reports), "outcome_counts": counts, "reports": reports},
	}, false)
}

// Only terminal results advance a cross-run baseline. A partial batch can produce
// progress reports before its single terminal result is known.
func watchReportOutcome(report WatchReport, aborted bool) (outcome, fingerprint, targetKey string) {
	facts := report.FactsSnapshot
	eventFacts, _ := facts["event_facts"].(map[string]any)
	summary, _ := eventFacts["batch_summary"].(map[string]any)
	sources := []map[string]any{facts, summary, eventFacts}
	for _, source := range sources {
		if key, ok := source["target_key"].(string); ok && key != "" {
			targetKey = key
			break
		}
	}
	if aborted || report.Kind == "aborted" {
		return "aborted", "", targetKey
	}
	if report.Kind == "partial_timeout" || (report.Kind == "incremental" && facts["close_state"] != batchComplete) {
		return "", "", targetKey
	}
	for _, source := range sources {
		outcome = combineWatchOutcomes(outcome, watchFactsOutcome(source))
	}
	items, _ := facts["items"].(map[string]WatchBatchItem)
	for _, item := range items {
		outcome = combineWatchOutcomes(outcome, item.Status)
	}
	if outcome != "failed" {
		return outcome, "", targetKey
	}
	for _, item := range items {
		if item.Status == "failed" {
			sources = append(sources, item.Facts)
		}
	}
	return outcome, watchFailureFingerprint(sources), targetKey
}

func combineWatchOutcomes(a, b string) string {
	switch {
	case a == "failed" || b == "failed":
		return "failed"
	case a == "aborted" || b == "aborted":
		return "aborted"
	case a == "succeeded" || b == "succeeded":
		return "succeeded"
	}
	return ""
}

func watchFactsOutcome(facts map[string]any) string {
	succeeded := false
	for _, field := range []string{"outcome", "status"} {
		status, _ := facts[field].(string)
		switch strings.ToLower(strings.TrimSpace(status)) {
		case "success", "successful", "succeed", "succeeded":
			succeeded = true
		case "failed", "failure", "fault", "error", "timeout", "exec_timeout", "queue_timeout", "terminate":
			return "failed"
		case "abort", "aborted", "canceled", "cancelled":
			return "aborted"
		}
		if succeeded {
			break
		}
	}
	if positiveWatchCount(facts["failed_count"]) {
		return "failed"
	}
	for _, field := range []string{"failed_steps", "failed_items"} {
		if values, _ := facts[field].([]any); len(values) != 0 {
			return "failed"
		}
	}
	if succeeded && !positiveWatchCount(facts["running_count"]) && !positiveWatchCount(facts["aborted_count"]) {
		return "succeeded"
	}
	return ""
}

func positiveWatchCount(value any) bool {
	switch count := value.(type) {
	case float64:
		return count > 0
	case int:
		return count > 0
	}
	return false
}

func watchFailureFingerprint(sources []map[string]any) string {
	for _, fields := range [][]string{
		{"failure_fingerprint", "fingerprint", "root_cause"},
		{"failed_steps", "failed_items"},
		{"error_summary", "error"},
	} {
		var causes []string
		for _, source := range sources {
			for _, field := range fields {
				switch value := source[field].(type) {
				case string:
					if key := strings.Join(strings.Fields(value), " "); key != "" {
						causes = append(causes, key)
					}
				case []any:
					for _, item := range value {
						if key := watchFailureItemKey(item); key != "" {
							causes = append(causes, key)
						}
					}
				}
			}
		}
		if len(causes) > 0 {
			slices.Sort(causes)
			sum := sha256.Sum256([]byte(strings.Join(slices.Compact(causes), "\x00")))
			return hex.EncodeToString(sum[:8])
		}
	}
	return ""
}

func watchFailureItemKey(value any) string {
	switch item := value.(type) {
	case string:
		return strings.Join(strings.Fields(item), " ")
	case map[string]any:
		var identity []string
		for _, field := range []string{"stage", "job", "task_id", "step", "id", "key", "name", "code", "error_code"} {
			if part, _ := item[field].(string); strings.TrimSpace(part) != "" {
				identity = append(identity, field+"="+strings.Join(strings.Fields(part), " "))
			}
		}
		if len(identity) > 0 {
			return strings.Join(identity, "|")
		}
		summary, _ := item["error_summary"].(string)
		return strings.Join(strings.Fields(summary), " ")
	}
	return ""
}
