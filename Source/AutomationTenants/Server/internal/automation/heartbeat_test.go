package automation

import (
	"os"
	"testing"
	"time"
)

// Anchor: Docs/automation-tenants-server.md#durability
func TestPurePollCheckpointsOnlyHeartbeats(t *testing.T) {
	s := mockService(t)
	p := PollRequest{MachineName: "orchard-box", Tasks: []Task{{ID: "job", Name: "Mock job", CanRun: true}}}
	if _, err := s.poll(p); err != nil {
		t.Fatal(err)
	}
	path := s.store.stateFile("orchard")
	before, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	for range 2 {
		s.store.seenOnDisk["orchard"] = time.Time{}
		if _, err = s.poll(p); err != nil {
			t.Fatal(err)
		}
	}
	after, err := os.Stat(path)
	if err != nil {
		t.Fatal(err)
	}
	if !os.SameFile(before, after) {
		t.Fatal("pure poll replaced tenant state")
	}
	seen := s.store.states["orchard"].Machines[p.MachineName].LastSeen
	if err = s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	if seen.IsZero() || !reopened.states["orchard"].Machines[p.MachineName].LastSeen.Equal(seen) {
		t.Fatal("heartbeat lost on restart")
	}
}
