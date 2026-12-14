package automation

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"time"
)

func (s *store) heartbeatFile(tenant string) string {
	return filepath.Join(filepath.Dir(s.stateFile(tenant)), "heartbeats.json")
}

// Caller holds store.mu. A pure poll never copies the run history.
func (s *store) checkpointHeartbeats(state *tenantState, now time.Time) error {
	id := state.TenantID
	if now.Sub(s.seenOnDisk[id]) < heartbeatPersist {
		return nil
	}
	times := make(map[string]time.Time, len(state.Machines))
	for key, m := range state.Machines {
		times[key] = m.LastSeen
	}
	if err := writeAtomic(s.heartbeatFile(id), times); err != nil {
		return err
	}
	s.seenOnDisk[id] = now
	return nil
}

func (s *store) restoreHeartbeats(state *tenantState) error {
	data, err := os.ReadFile(s.heartbeatFile(state.TenantID))
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	var times map[string]time.Time
	if err = json.Unmarshal(data, &times); err != nil {
		return err
	}
	for key, seen := range times {
		if m, ok := state.Machines[key]; ok && seen.After(m.LastSeen) {
			m.LastSeen = seen
			state.Machines[key] = m
		}
	}
	return nil
}
