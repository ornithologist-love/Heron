package automation

import (
	"slices"
	"strings"
	"time"
)

// Run transitions and the derived Watch events share the tenant state write.
func (s *store) recordPregelWatchEvents(before, after *tenantState) {
	now := time.Now().UTC()
	var watches []Watch
	for _, watch := range after.Watches {
		if watch.SensorType == "pregel" && watch.Status == "active" && watch.TTLExpiresAt.After(now) {
			watches = append(watches, watch)
		}
	}
	if len(watches) == 0 {
		return
	}
	var finished []RemoteRun
	for id, run := range after.Runs {
		previous := before.Runs[id].State
		if run.ParentRunID == "" && pregelWatchOutcome(run.State) != "" && !terminal(previous) && pregelWatchOutcome(previous) == "" {
			finished = append(finished, run)
		}
	}
	if len(finished) == 0 {
		return
	}
	slices.SortFunc(watches, func(a, b Watch) int { return strings.Compare(a.ID, b.ID) })
	slices.SortFunc(finished, func(a, b RemoteRun) int {
		if order := a.UpdatedAt.Compare(b.UpdatedAt); order != 0 {
			return order
		}
		return strings.Compare(a.ID, b.ID)
	})
	for _, run := range finished {
		for _, watch := range watches {
			if !matchesPregelWatch(watch.TargetSpec, run) {
				continue
			}
			event := pregelWatchEvent(watch.ID, run, now)
			audit := WatchAuditEntry{WatchID: event.WatchID, EventID: event.EventID, Detail: event.EventKind, OccurredAt: now}
			if _, seen := after.WatchSeenEvents[event.EventID]; seen {
				audit.Stage = "event_duplicate"
				after.addWatchAudit(audit)
				continue
			}
			after.rememberWatchEvent(event.EventID, now)
			audit.Stage = "event_received"
			after.addWatchAudit(audit)
			s.addWatchReport(after, WatchReport{WatchID: event.WatchID, EventID: event.EventID, Kind: "event",
				FactsSnapshot: event.Facts, EvidenceRefs: event.EvidenceRefs, CreatedAt: now}, event.Aborted)
		}
	}
}

func matchesPregelWatch(target map[string]any, run RemoteRun) bool {
	for key, actual := range map[string]string{
		"task_id": run.TaskID, "task_name": run.TaskName, "pool_id": run.PoolID, "machine_name": run.MachineName,
	} {
		if expected, specified := target[key]; specified && expected != actual {
			return false
		}
	}
	return true
}

func pregelWatchOutcome(state string) string {
	switch state {
	case "completed", "succeeded":
		return "succeeded"
	case "failed":
		return "failed"
	case "canceled", "cancelled":
		return "aborted"
	}
	return ""
}

func pregelWatchEvent(watchID string, run RemoteRun, now time.Time) WatchEvent {
	outcome := pregelWatchOutcome(run.State)
	targetKey := run.TaskID
	if targetKey == "" {
		targetKey = run.TaskName
	}
	facts := map[string]any{
		"run_id": run.ID, "task_id": run.TaskID, "task_name": run.TaskName, "machine_name": run.MachineName,
		"pool_id": run.PoolID, "status": outcome, "raw_state": run.State, "detail": run.Detail,
		"target_key": targetKey, "created_by": run.CreatedBy,
	}
	if outcome == "failed" && run.Detail != "" {
		facts["error_summary"] = run.Detail
	}
	occurredAt := run.UpdatedAt
	if occurredAt.IsZero() {
		occurredAt = now
	}
	return WatchEvent{
		EventID: "pregel:" + watchID + ":" + run.ID + ":" + run.State,
		WatchID: watchID, OccurredAt: occurredAt, EventKind: "run_finished", Aborted: outcome == "aborted", Facts: facts,
		EvidenceRefs: []WatchEvidenceRef{{Kind: "pregel_run", Label: run.TaskName + " @ " + run.MachineName, Ref: run.ID}},
	}
}
