package automation

import (
	"bytes"
	"encoding/json"
	"errors"
	"net/http"
	"os"
	"strings"
	"testing"
	"time"
)

// Anchor: Docs/automation-tenants-server.md#durability
func TestProgressChangesOnlyItsRunAndSurvivesRestart(t *testing.T) {
	s := mockService(t)
	const tenant = "orchard"
	id := seedRun(t, s, tenant)
	const initial = `{"run_id":"batch","task_id":"job","status":"running","revision":1,"owner_started_utc_ticks":9007199254740993,"steps":[{"key":"stage","children":[{"key":"leaf","progress":0},{"key":"sibling"}]}]}`
	start := postAgentRunReport(t, s, id, ReportRequest{MachineName: "orchard-box", Snapshot: json.RawMessage(initial)})
	if len(start.Snapshot) != 0 {
		t.Fatal("sender received a second copy of the graph")
	}
	path := s.store.stateFile(tenant)
	mark := time.Now().Add(-time.Hour).Truncate(time.Second)
	if err := os.Chtimes(path, mark, mark); err != nil {
		t.Fatal(err)
	}
	delta := ReportRequest{MachineName: "orchard-box", LocalRunID: "batch", Progress: &progressReport{
		BaseRevision: 1, Revision: 5, Summary: "working",
		Steps: []stepChange{{[]int{0}, json.RawMessage(`{"key":"stage","detail":"busy","children":[]}`)},
			{[]int{0, 0}, json.RawMessage(`{"key":"leaf","progress":0.5}`)}},
	}}
	progress := postAgentRunReport(t, s, id, delta)
	if replay := postAgentRunReport(t, s, id, delta); replay.Revision != progress.Revision || replay.Revision != start.Revision+1 {
		t.Fatal("lost acknowledgement replayed a transition")
	}
	stale := delta
	stale.Progress = &progressReport{BaseRevision: 2, Revision: 6}
	var conflict *apiFault
	if _, err := s.report(id, stale); !errors.As(err, &conflict) || conflict.status != http.StatusConflict {
		t.Fatalf("stale baseline: %v", err)
	}
	info, err := os.Stat(path)
	if err != nil || !info.ModTime().Equal(mark) {
		t.Fatal("progress rewrote the tenant index")
	}
	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	run := reopened.states[tenant].Runs[id]
	if run.Revision != progress.Revision || run.Detail != "working" || !bytes.Contains(run.Snapshot, []byte(`"progress":0.5`)) ||
		!bytes.Contains(run.Snapshot, []byte(`"key":"sibling"`)) || !bytes.Contains(run.Snapshot, []byte("9007199254740993")) {
		t.Fatal("progress, sibling or 64-bit identity lost during recovery")
	}
	finished := json.RawMessage(`{"run_id":"batch","task_id":"job","status":"succeeded","revision":7,"trigger":"manual","ended_at":"2020-01-01T00:15:00Z","artifacts":["` + strings.Repeat("z", 1<<20) + `"]}`)
	postAgentRunReport(t, s, id, ReportRequest{MachineName: "orchard-box", Snapshot: finished})
	rev := int64(5)
	receipt := ReportRequest{MachineName: "orchard-box", LocalRunID: "batch", State: "succeeded", CompletedRevision: &rev, LogsComplete: true}
	if _, err = s.report(id, receipt); err == nil {
		t.Fatal("stale log confirmation was accepted")
	}
	rev = 7
	end := postAgentRunReport(t, s, id, receipt)
	if !end.LogsComplete || !bytes.Equal(reopened.states[tenant].Runs[id].Snapshot, finished) {
		t.Fatal("log acknowledgement replaced final snapshot")
	}
	detail := reopened.states[tenant].Runs[id]
	list := listRun(detail)
	child, err := childReceipt(detail, nil)
	if err != nil || len(child.Snapshot) != 0 || bytes.Contains(list.Snapshot, []byte("artifacts")) || !bytes.Contains(list.Snapshot, []byte("manual")) || !bytes.Contains(list.Snapshot, []byte("ended_at")) {
		t.Fatal("list or parent received the attachment catalog or lost run timing")
	}
	index, err := os.ReadFile(path)
	if err != nil || len(index) >= len(finished)/10 || bytes.Contains(index, []byte("artifacts")) {
		t.Fatal("final artifacts were inlined into tenant index")
	}
}

// Anchor: Docs/automation-tenants-server.md#durability
func TestInlineHistoryMigratesWithoutPublishingUncommittedResult(t *testing.T) {
	s := mockService(t)
	id := seedRun(t, s, "orchard")
	legacy := s.store.states["orchard"]
	run := legacy.Runs[id]
	run.LocalRunID = "local"
	run.Snapshot = json.RawMessage(`{"run_id":"local","task_id":"job","status":"running","revision":2,"summary":"original"}`)
	legacy.Runs[id] = run
	if err := writeAtomic(s.store.stateFile("orchard"), legacy); err != nil {
		t.Fatal(err)
	}
	reopen := func() {
		t.Helper()
		if err := s.store.lock.Close(); err != nil {
			t.Fatal(err)
		}
		store, err := openStore(s.config)
		if err != nil {
			t.Fatal(err)
		}
		s.store = store
	}
	reopen()
	if err := s.store.change("orchard", func(*tenantState) error { return nil }); err != nil {
		t.Fatal(err)
	}
	persisted := s.store.states["orchard"].Runs[id]
	var link snapshotLink
	if err := json.Unmarshal(persisted.snapshotLink, &link); err != nil {
		t.Fatal(err)
	}
	// Interrupted transition, before the transaction can publish its index.
	persisted.Snapshot = json.RawMessage(`{"run_id":"local","task_id":"job","status":"failed","revision":8}`)
	persisted.Revision++
	if err := s.store.writeSnapshot("orchard", persisted, 3-link.Slot); err != nil {
		t.Fatal(err)
	}
	reopen()
	if actual := s.store.states["orchard"].Runs[id]; actual.State != "running" || !bytes.Equal(actual.Snapshot, run.Snapshot) {
		t.Fatal("uncommitted snapshot replaced the previously committed result")
	}
}
