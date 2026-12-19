package automation

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"time"
)

// Only the persisted tenant index contains these links. Native snapshots remain
// immutable in memory and on the wire. The slot is never a caller-supplied path.
type snapshotLink struct {
	Slot     uint8  `json:"snapshot_slot"`
	RunID    string `json:"run_id"`
	TaskID   string `json:"task_id"`
	Status   string `json:"status"`
	Revision int64  `json:"revision"`
	runTiming
}

type storedSnapshot struct {
	ID        string          `json:"id"`
	Revision  int64           `json:"revision"`
	UpdatedAt time.Time       `json:"updated_at"`
	Detail    string          `json:"detail"`
	Snapshot  json.RawMessage `json:"snapshot"`
}

func (s *store) snapshotPath(tenant, id string, slot uint8) string {
	return filepath.Join(s.directory, "tenants", tenant, "runs", id, fmt.Sprintf("snapshot-%d.json", slot))
}

func (s *store) writeSnapshot(tenant string, run RemoteRun, slot uint8) error {
	if !runID.MatchString(run.ID) || (slot != 1 && slot != 2) {
		return errors.New("invalid run snapshot target")
	}
	return writeAtomic(s.snapshotPath(tenant, run.ID, slot), storedSnapshot{
		ID: run.ID, Revision: run.Revision, UpdatedAt: run.UpdatedAt, Detail: run.Detail, Snapshot: run.Snapshot,
	})
}

// Inline records from before the split remain readable until the next commit.
func (s *store) restoreSnapshots(state *tenantState) error {
	for id, run := range state.Runs {
		if !bytes.Contains(run.Snapshot, []byte(`"snapshot_slot"`)) {
			continue
		}
		var link snapshotLink
		if err := json.Unmarshal(run.Snapshot, &link); err != nil {
			return err
		}
		if link.Slot == 0 {
			continue
		}
		if !runID.MatchString(id) || run.ID != id || (link.Slot != 1 && link.Slot != 2) {
			return errors.New("invalid run snapshot link")
		}
		raw, err := os.ReadFile(s.snapshotPath(state.TenantID, id, link.Slot))
		if err != nil {
			return err
		}
		var stored storedSnapshot
		if json.Unmarshal(raw, &stored) != nil || stored.ID != id {
			return errors.New("run snapshot does not match its index")
		}
		header, ok, err := snapshotInfo(stored.Snapshot)
		if err != nil || !ok || header.RunID != link.RunID || header.TaskID != link.TaskID || header.Status != link.Status || header.Revision < link.Revision {
			return errors.New("invalid stored native snapshot")
		}
		// A progress checkpoint can be newer than the index. It may never
		// change state, release resources or rewind a stop/review decision.
		if stored.Revision > run.Revision {
			if run.State != "running" || header.Status != run.State || run.LocalRunID != header.RunID {
				return errors.New("invalid progress checkpoint")
			}
			run.Revision, run.UpdatedAt, run.Detail = stored.Revision, stored.UpdatedAt, stored.Detail
		}
		run.snapshotLink, run.Snapshot = run.Snapshot, stored.Snapshot
		state.Runs[id] = run
	}
	return nil
}

// The JSON transaction copy still isolates every mutable field. A snapshot can
// only be replaced, never edited in place, so no transaction copies its bytes.
func (state *tenantState) index() tenantState {
	index := *state
	index.Runs = make(map[string]RemoteRun, len(state.Runs))
	for id, run := range state.Runs {
		run.Snapshot = run.snapshotLink
		index.Runs[id] = run
	}
	return index
}

// State transitions write the inactive slot first. A crash before the atomic
// index rename leaves the previous snapshot and resource ledger consistent.
func (s *store) persistTenant(state *tenantState) error {
	var obsolete []string
	for id, run := range state.Runs {
		if len(run.Snapshot) == 0 {
			continue
		}
		var previous RemoteRun
		if old := s.states[state.TenantID]; old != nil {
			previous = old.Runs[id]
		}
		if len(run.snapshotLink) != 0 && (previous.ID == "" || bytes.Equal(previous.Snapshot, run.Snapshot)) {
			continue
		}
		header, ok, err := snapshotInfo(run.Snapshot)
		if err != nil || !ok || id != run.ID {
			return errors.New("invalid native snapshot at commit")
		}
		var old snapshotLink
		if len(previous.snapshotLink) != 0 {
			if err := json.Unmarshal(previous.snapshotLink, &old); err != nil {
				return err
			}
		}
		slot := uint8(1)
		if old.Slot != 0 {
			slot = 3 - old.Slot
			obsolete = append(obsolete, s.snapshotPath(state.TenantID, id, old.Slot))
		}
		if err := s.writeSnapshot(state.TenantID, run, slot); err != nil {
			return err
		}
		run.snapshotLink, err = json.Marshal(snapshotLink{slot, header.RunID, header.TaskID, header.Status, header.Revision, header.runTiming})
		if err != nil {
			return err
		}
		state.Runs[id] = run
	}
	index := state.index()
	if err := writeAtomic(s.stateFile(state.TenantID), &index); err != nil {
		return err
	}
	for _, path := range obsolete {
		_ = os.Remove(path)
	}
	return nil
}
