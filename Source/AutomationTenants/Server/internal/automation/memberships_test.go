package automation

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"slices"
	"strings"
	"testing"
)

// Anchor: Docs/automation-tenants-server.md#tenant-boundary
func TestMembershipRemovalWaitsForTerminalRunLogReceipt(t *testing.T) {
	s := mockService(t)
	id := seedRun(t, s, "orchard")
	const path = "/internal/machine-memberships"
	const machine = "orchard-box"
	remove := func() *httptest.ResponseRecorder {
		reply := httptest.NewRecorder()
		s.serve(reply, httptest.NewRequest(http.MethodPost, path,
			strings.NewReader(`{"machine_name":"orchard-box","tenant_ids":[]}`)))
		return reply
	}
	assertMemberships := func(want []string) {
		t.Helper()
		reply := httptest.NewRecorder()
		s.serve(reply, httptest.NewRequest(http.MethodGet, path, nil))
		var view machineMemberships
		if err := json.Unmarshal(reply.Body.Bytes(), &view); reply.Code != http.StatusOK || err != nil {
			t.Fatalf("membership view: HTTP %d %s (%v)", reply.Code, reply.Body, err)
		}
		if got := view.Machines[machine]; !slices.Equal(got, want) {
			t.Fatalf("memberships for %s = %v, want %v", machine, got, want)
		}
	}

	report := ReportRequest{MachineName: machine, State: "succeeded"}
	if run := postAgentRunReport(t, s, id, report); run.State != report.State || run.LogsComplete {
		t.Fatalf("expected a terminal run awaiting log delivery: %+v", run)
	}
	if reply := remove(); reply.Code != http.StatusConflict {
		t.Fatalf("removal before final log receipt: HTTP %d %s", reply.Code, reply.Body)
	}
	assertMemberships([]string{"orchard"})

	report.LogsComplete = true
	if run := postAgentRunReport(t, s, id, report); run.State != report.State || !run.LogsComplete {
		t.Fatalf("expected a terminal run with complete logs: %+v", run)
	}
	if reply := remove(); reply.Code != http.StatusOK {
		t.Fatalf("removal after final log receipt: HTTP %d %s", reply.Code, reply.Body)
	}
	assertMemberships(nil)
}

func postAgentRunReport(t *testing.T, s *service, id string, report ReportRequest) RemoteRun {
	t.Helper()
	body, err := json.Marshal(report)
	if err != nil {
		t.Fatal(err)
	}
	reply := httptest.NewRecorder()
	s.serve(reply, httptest.NewRequest(http.MethodPost, "/api/agent/automation/runs/"+id+"/report", bytes.NewReader(body)))
	var run RemoteRun
	if err := json.Unmarshal(reply.Body.Bytes(), &run); reply.Code != http.StatusOK || err != nil {
		t.Fatalf("run report: HTTP %d %s (%v)", reply.Code, reply.Body, err)
	}
	return run
}
