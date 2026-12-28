package automation

import "encoding/json"

// Listing runs and waiting for a child must not transfer the artifact catalog.
// The detail endpoint still returns the exact native snapshot.
type runTiming struct {
	Trigger   string          `json:"trigger,omitempty"`
	StartedAt json.RawMessage `json:"started_at,omitempty"`
	EndedAt   json.RawMessage `json:"ended_at,omitempty"`
}

type activeStep struct {
	Title    string       `json:"title"`
	State    string       `json:"state"`
	IsStage  bool         `json:"is_stage,omitempty"`
	Children []activeStep `json:"children,omitempty"`
}

func activePath(steps []activeStep) []activeStep {
	for _, step := range steps {
		step.Children = activePath(step.Children)
		if len(step.Children) > 0 || step.State == "running" || step.State == "queued" || step.State == "awaiting_review" {
			return []activeStep{step}
		}
	}
	return nil
}

func listRun(run RemoteRun) RemoteRun {
	run.Output, run.Subgraph = nil, nil
	if len(run.Snapshot) == 0 {
		return run
	}
	var summary struct {
		runTiming
		Steps []activeStep `json:"steps,omitempty"`
	}
	if terminal(run.State) && len(run.snapshotLink) > 0 {
		// Timing is part of the compact index. Never decode old attachments here.
		_ = json.Unmarshal(run.snapshotLink, &summary.runTiming)
	} else if terminal(run.State) {
		_ = json.Unmarshal(run.Snapshot, &summary.runTiming)
	} else {
		_ = json.Unmarshal(run.Snapshot, &summary)
		summary.Steps = activePath(summary.Steps)
	}
	run.Snapshot, _ = json.Marshal(summary)
	return run
}

func childReceipt(run RemoteRun, err error) (RemoteRun, error) {
	if err != nil {
		return RemoteRun{}, err
	}
	run.Subgraph, run.Parameters = nil, nil
	var snapshot struct {
		Result json.RawMessage `json:"subgraph_result,omitempty"`
	}
	if run.State == "failed" || run.State == "cancelled" || run.State == "skipped" || run.State == "awaiting_review" {
		_ = json.Unmarshal(run.Snapshot, &snapshot)
	}
	run.Snapshot = nil
	if len(snapshot.Result) > 0 {
		run.Snapshot, _ = json.Marshal(snapshot)
	}
	return run, nil
}
