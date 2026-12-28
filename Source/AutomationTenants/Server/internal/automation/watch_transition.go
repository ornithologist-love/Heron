package automation

import (
	"math"
	"slices"
	"strings"
	"time"
)

type WatchTriggerRule struct {
	NotifyOnInitial bool     `json:"notify_on_initial,omitempty"`
	FromStates      []string `json:"from_states,omitempty"`
	ToStates        []string `json:"to_states,omitempty"`
	Operator        string   `json:"operator,omitempty"`
	ThresholdValue  *float64 `json:"threshold_value,omitempty"`
}

type WatchStateSnapshot struct {
	State        string    `json:"state,omitempty"`
	HasState     bool      `json:"has_state,omitempty"`
	Value        float64   `json:"value,omitempty"`
	HasValue     bool      `json:"has_value,omitempty"`
	ThresholdMet bool      `json:"threshold_met,omitempty"`
	UpdatedAt    time.Time `json:"updated_at,omitempty,omitzero"`
}

type WatchTransitionDiff struct {
	PreviousState string   `json:"previous_state,omitempty"`
	CurrentState  string   `json:"current_state,omitempty"`
	PreviousValue *float64 `json:"previous_value,omitempty"`
	CurrentValue  *float64 `json:"current_value,omitempty"`
	ThresholdMet  *bool    `json:"threshold_met,omitempty"`
}

func validateWatchTriggerRule(watch Watch) error {
	rule := watch.TriggerRule
	if rule == nil || watch.TriggerKind != "threshold" {
		return nil
	}
	switch rule.Operator {
	case "lt", "lte", "gt", "gte", "eq":
	default:
		return fault(400, "观察任务 trigger_rule.operator 无效。")
	}
	if rule.ThresholdValue == nil || math.IsNaN(*rule.ThresholdValue) || math.IsInf(*rule.ThresholdValue, 0) {
		return fault(400, "观察任务 trigger_rule.threshold_value 必须是有限数值。")
	}
	return nil
}

func (rule WatchTriggerRule) thresholdMet(value float64) bool {
	threshold := *rule.ThresholdValue
	switch rule.Operator {
	case "lt":
		return value < threshold
	case "lte":
		return value <= threshold
	case "gt":
		return value > threshold
	case "gte":
		return value >= threshold
	case "eq":
		return value == threshold
	}
	return false
}

func (state *tenantState) applyWatchTrigger(watch Watch, report *WatchReport) string {
	rule := watch.TriggerRule
	if rule == nil || watch.TriggerKind == "terminal_batch" {
		return ""
	}

	key := watch.ID
	if target, _ := report.FactsSnapshot["target_key"].(string); target != "" {
		key += ":" + target
	}
	previous, seen := state.WatchSnapshots[key]
	current := WatchStateSnapshot{UpdatedAt: report.CreatedAt}
	current.State, current.HasState = report.FactsSnapshot["state"].(string)
	switch value := report.FactsSnapshot["value"].(type) {
	case float64:
		current.Value, current.HasValue = value, true
	case int:
		current.Value, current.HasValue = float64(value), true
	}

	var reason string
	switch watch.TriggerKind {
	case "state_transition":
		if !current.HasState {
			return "missing_state"
		}
		report.Kind = "transition"
		toMatches := len(rule.ToStates) == 0 || slices.Contains(rule.ToStates, current.State)
		switch {
		case !seen && (!rule.NotifyOnInitial || !toMatches):
			reason = "initial_snapshot"
		case seen && previous.State == current.State:
			reason = "steady_state_unchanged"
		case seen && (!toMatches || (len(rule.FromStates) > 0 && !slices.Contains(rule.FromStates, previous.State))):
			reason = "state_filter_mismatch"
		}
	case "threshold":
		if !current.HasValue {
			return "missing_value"
		}
		report.Kind = "threshold"
		current.ThresholdMet = rule.thresholdMet(current.Value)
		switch {
		case !seen && (!rule.NotifyOnInitial || !current.ThresholdMet):
			reason = "initial_snapshot"
		case !current.ThresholdMet:
			reason = "threshold_not_met"
		case previous.ThresholdMet:
			reason = "threshold_already_met"
		}
	}
	if state.WatchSnapshots == nil {
		state.WatchSnapshots = map[string]WatchStateSnapshot{}
	}
	state.WatchSnapshots[key] = current
	if reason != "" {
		return reason
	}

	diff := &WatchTransitionDiff{PreviousState: previous.State, CurrentState: current.State}
	if previous.HasValue {
		diff.PreviousValue = &previous.Value
	}
	if current.HasValue {
		diff.CurrentValue = &current.Value
	}
	if watch.TriggerKind == "threshold" {
		diff.ThresholdMet = &current.ThresholdMet
	}
	report.TransitionDiff = diff
	return ""
}

func (state *tenantState) updateWatchSnapshots(watch Watch) {
	rule := watch.TriggerRule
	if rule != nil && watch.TriggerKind != "threshold" {
		return
	}
	for key, snapshot := range state.WatchSnapshots {
		if key != watch.ID && !strings.HasPrefix(key, watch.ID+":") {
			continue
		}
		if rule == nil {
			delete(state.WatchSnapshots, key)
		} else {
			snapshot.ThresholdMet = rule.thresholdMet(snapshot.Value)
			state.WatchSnapshots[key] = snapshot
		}
	}
}
