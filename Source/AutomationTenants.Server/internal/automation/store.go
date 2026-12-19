package automation

import (
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"slices"
	"sync"
	"time"
)

type tenantState struct {
	SchemaVersion     int                            `json:"schema_version"`
	TenantID          string                         `json:"tenant_id"`
	Machines          map[string]Machine             `json:"machines"`
	Runs              map[string]RemoteRun           `json:"runs"`
	Organization      *Organization                  `json:"organization,omitempty"`
	IgnoredRuns       map[string]string              `json:"ignored_runs,omitempty"`
	Outbox            []outboxEntry                  `json:"outbox,omitempty"`
	Schedules         map[string]TeamSchedule        `json:"schedules,omitempty"`
	Deployments       map[string]Deployment          `json:"deployments,omitempty"`
	Resources         *resourceLedger                `json:"resources,omitempty"`
	Watches           map[string]Watch               `json:"watches,omitempty"`
	WatchBatches      map[string]WatchBatch          `json:"watch_batches,omitempty"`
	WatchReports      map[string]WatchReport         `json:"watch_reports,omitempty"`
	WatchSeenEvents   map[string]time.Time           `json:"watch_seen_events,omitempty"`
	WatchOutbox       []watchOutboxEntry             `json:"watch_outbox,omitempty"`
	WatchBaselines    map[string]WatchBaseline       `json:"watch_baselines,omitempty"`
	WatchSnapshots    map[string]WatchStateSnapshot  `json:"watch_snapshots,omitempty"`
	WatchDeferred     map[string][]WatchDeferredItem `json:"watch_deferred,omitempty"`
	WatchWakeCounters map[string]WatchWakeCounter    `json:"watch_wake_counters,omitempty"`
	WatchMemory       map[string]WatchMemoryRule     `json:"watch_memory,omitempty"`
	WatchAudit        []WatchAuditEntry              `json:"watch_audit,omitempty"`
}

type store struct {
	mu          sync.Mutex
	directory   string
	states      map[string]*tenantState
	memberships map[string][]assignment
	logs        map[string]*runLogs
	lock        io.Closer
	hooks       map[string][]eventHookConfig
	wake        chan struct{}
	watchHooks  map[string][]watchHookConfig
	watchWake   chan struct{}
	// Last successful heartbeat checkpoint per tenant.
	seenOnDisk map[string]time.Time
}

func openStore(c config) (*store, error) {
	if err := os.MkdirAll(c.Directory, 0700); err != nil {
		return nil, err
	}
	lock, err := lockState(filepath.Join(c.Directory, "writer.lock"))
	if err != nil {
		return nil, errors.New("Go 后台状态目录已被另一写入者占用或不可写")
	}
	s := &store{directory: c.Directory, states: map[string]*tenantState{}, logs: map[string]*runLogs{}, lock: lock,
		hooks: map[string][]eventHookConfig{}, wake: make(chan struct{}, 1), seenOnDisk: map[string]time.Time{},
		watchHooks: map[string][]watchHookConfig{}, watchWake: make(chan struct{}, 1)}
	if err := s.loadMemberships(c); err != nil {
		lock.Close()
		return nil, err
	}
	for _, tenant := range c.Tenants {
		state := &tenantState{SchemaVersion: 1, TenantID: tenant.ID, Machines: map[string]Machine{}, Runs: map[string]RemoteRun{}}
		path := s.stateFile(tenant.ID)
		data, err := os.ReadFile(path)
		if err == nil {
			if json.Unmarshal(data, state) != nil || state.SchemaVersion != 1 || state.TenantID != tenant.ID || state.Machines == nil || state.Runs == nil {
				lock.Close()
				return nil, errors.New("远程自动化持久状态格式无效")
			}
		} else if !errors.Is(err, os.ErrNotExist) {
			lock.Close()
			return nil, err
		}
		if err := s.restoreSnapshots(state); err != nil {
			lock.Close()
			return nil, err
		}
		if len(tenant.GlobalResourceKeys) > 0 && state.Resources == nil {
			state.Resources = &resourceLedger{}
		}
		if ledger := state.Resources; ledger != nil {
			ledger.globalKeys = make(map[string]bool)
			for _, key := range tenant.GlobalResourceKeys {
				ledger.globalKeys[foldResourceKey(key)] = true
			}
			for id, entry := range ledger.Entries {
				if entry.active() && entry.Request.ParentContext != nil {
					entry.Claims = ledger.claimsFor(entry)
					ledger.Entries[id] = entry
				}
			}
		}
		for id, run := range state.Runs {
			if run.Source == "" {
				run.Source = "cloud"
				state.Runs[id] = run
			}
		}
		// Events for a hook removed from the configuration have no receiver left.
		kept := state.Outbox[:0]
		for _, entry := range state.Outbox {
			if slices.ContainsFunc(tenant.EventHooks, func(hook eventHookConfig) bool { return hook.Name == entry.Hook }) {
				kept = append(kept, entry)
			}
		}
		state.Outbox = kept
		if len(tenant.EventHooks) > 0 {
			s.hooks[tenant.ID] = tenant.EventHooks
		}
		state.WatchOutbox = slices.DeleteFunc(state.WatchOutbox, func(entry watchOutboxEntry) bool {
			return !slices.ContainsFunc(tenant.WatchHooks, func(hook watchHookConfig) bool { return hook.Name == entry.Hook })
		})
		if len(tenant.WatchHooks) > 0 {
			s.watchHooks[tenant.ID] = tenant.WatchHooks
		}
		if err := s.applyTaskCatalog(tenant, state); err != nil {
			lock.Close()
			return nil, err
		}
		if err := s.restoreHeartbeats(state); err != nil {
			lock.Close()
			return nil, err
		}
		s.states[tenant.ID] = state
	}
	return s, nil
}

func (s *store) stateFile(tenant string) string {
	return filepath.Join(s.directory, "tenants", tenant, "state.json")
}

var errNoStoreChange = errors.New("tenant state unchanged")

// The caller holds mu. Publish the new memory snapshot only after atomic persistence.
func (s *store) change(tenant string, apply func(*tenantState) error) error {
	index := s.states[tenant].index()
	data, err := json.Marshal(&index)
	if err != nil {
		return err
	}
	var next tenantState
	if err := json.Unmarshal(data, &next); err != nil {
		return err
	}
	for id, run := range next.Runs {
		original := s.states[tenant].Runs[id]
		run.Snapshot, run.snapshotLink = original.Snapshot, original.snapshotLink
		next.Runs[id] = run
	}
	// The JSON transaction copy deliberately excludes runtime configuration.
	if next.Resources != nil {
		next.Resources.globalKeys = s.states[tenant].Resources.globalKeys
	}
	if err := apply(&next); err != nil {
		if err == errNoStoreChange {
			return nil
		}
		return err
	}
	before := s.states[tenant]
	next.reapEndedResources(before.Runs, time.Now().UTC())
	s.recordEvents(tenant, before, &next)
	s.recordPregelWatchEvents(before, &next)
	if err := s.persistTenant(&next); err != nil {
		return err
	}
	s.states[tenant] = &next
	if len(next.WatchOutbox) > len(before.WatchOutbox) {
		select {
		case s.watchWake <- struct{}{}:
		default:
		}
	}
	return nil
}

func writeAtomic(path string, value any) error {
	directory := filepath.Dir(path)
	if err := os.MkdirAll(directory, 0700); err != nil {
		return err
	}
	f, err := os.CreateTemp(directory, ".state-*")
	if err != nil {
		return err
	}
	defer os.Remove(f.Name())
	if err = f.Chmod(0600); err == nil {
		err = json.NewEncoder(f).Encode(value)
	}
	if err == nil {
		err = f.Sync()
	}
	closed := f.Close()
	if err == nil {
		err = closed
	}
	if err != nil {
		return err
	}
	return os.Rename(f.Name(), path)
}
