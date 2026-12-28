package automation

import (
	"bytes"
	"encoding/json"
)

// A delta only replaces individual nodes in an already accepted running graph.
// Structural edits, review and terminal transitions require a new snapshot.
type progressReport struct {
	BaseRevision int64        `json:"base_revision"`
	Revision     int64        `json:"revision"`
	Summary      string       `json:"summary"`
	Warning      string       `json:"warning"`
	Steps        []stepChange `json:"steps"`
}

type stepChange struct {
	Path []int           `json:"path"`
	Step json.RawMessage `json:"step"`
}

func (delta progressReport) apply(run RemoteRun, localID string) (json.RawMessage, error) {
	if run.State != "running" || localID == "" || run.LocalRunID != localID {
		return nil, fault(409, "进度基线已变化，请重新同步运行快照。")
	}
	base, ok, err := snapshotInfo(run.Snapshot)
	if err != nil || !ok || base.Status != "running" || base.RunID != localID {
		return nil, fault(409, "未收到可用的运行快照。")
	}
	if delta.Revision <= delta.BaseRevision || delta.BaseRevision < 0 {
		return nil, fault(400, "无效的进度版本。")
	}
	if delta.Revision <= base.Revision {
		return nil, nil // retry after a lost acknowledgement
	}
	if delta.BaseRevision != base.Revision {
		return nil, fault(409, "进度版本不连续，请重新同步运行快照。")
	}
	var snapshot map[string]json.RawMessage
	if err := json.Unmarshal(run.Snapshot, &snapshot); err != nil {
		return nil, err
	}
	if len(delta.Steps) > 0 {
		// Keep all non-step fields opaque, including 64-bit timestamps and IDs.
		var steps []any
		reader := json.NewDecoder(bytes.NewReader(snapshot["steps"]))
		reader.UseNumber()
		if reader.Decode(&steps) != nil {
			return nil, fault(409, "缺少步骤基线。")
		}
		for _, change := range delta.Steps {
			if len(change.Path) == 0 {
				return nil, fault(400, "步骤路径不能为空。")
			}
			var step map[string]json.RawMessage
			var key string
			if json.Unmarshal(change.Step, &step) != nil || json.Unmarshal(step["key"], &key) != nil || key == "" {
				return nil, fault(400, "无效的步骤更新。")
			}
			nodes := steps
			for depth, index := range change.Path {
				if index < 0 || index >= len(nodes) {
					return nil, fault(409, "步骤位置已变化。")
				}
				current, ok := nodes[index].(map[string]any)
				if !ok {
					return nil, fault(409, "步骤结构已变化。")
				}
				if depth == len(change.Path)-1 {
					if current["key"] != key {
						return nil, fault(409, "步骤标识已变化。")
					}
					delete(step, "children")
					for field, raw := range step {
						current[field] = raw
					}
					continue
				}
				nodes, _ = current["children"].([]any)
			}
		}
		snapshot["steps"], err = json.Marshal(steps)
		if err != nil {
			return nil, err
		}
	}
	snapshot["revision"], _ = json.Marshal(delta.Revision)
	snapshot["summary"], _ = json.Marshal(delta.Summary)
	snapshot["warning"], _ = json.Marshal(delta.Warning)
	raw, err := json.Marshal(snapshot)
	if len(raw) > maxRunReport {
		return nil, fault(413, "合并后的运行快照超出大小限制。")
	}
	return raw, err
}
