package automation

import (
	"archive/zip"
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"strings"
	"testing"
	"time"
)

// Anchor: Docs/automation-tenants-server.md#tenant-resource-pools
func TestWorkerPollCommitsChildQueueTimeoutBeforeDispatch(t *testing.T) {
	for _, test := range []struct{ name, state string }{
		{"named queued", "queued"}, {"pool queued", "queued"}, {"named accepted", "accepted"},
	} {
		t.Run(test.name, func(t *testing.T) {
			s := mockService(t)
			if test.name == "pool queued" {
				tenant := s.config.tenantByID["orchard"]
				tenant.Pools[0].PullSubgraphs = true
				s.config.tenantByID[tenant.ID] = tenant
			}
			poll := PollRequest{MachineName: "orchard-box", Capabilities: []string{mutexCapability, subgraphCapability},
				Tasks: []Task{{ID: "job", Name: "Mock job", CanRun: true}}}
			if _, err := s.poll(poll); err != nil {
				t.Fatal(err)
			}
			child, _ := seedExpiredChild(t, s, time.Now().Add(-time.Minute), func(run *RemoteRun, state *tenantState) {
				run.State = test.state
				if test.name == "pool queued" {
					run.PullFromPool, run.MachineName = true, ""
				}
				if test.state == "accepted" {
					accepted := run.CreatedAt
					run.AcceptedAt = &accepted
					state.Resources = &resourceLedger{}
					state.Resources.add(resourceEntry{Request: resourceRequest{RequestID: "mock-request", RunID: run.ChildRunID},
						Owner: run.MachineName, RemoteRunID: run.ID, State: "pending"})
				}
			})
			mail, err := s.poll(poll)
			if err != nil {
				t.Fatal(err)
			}
			state := readResourceState(t, s, child.TenantID)
			run := state.Runs[child.ID]
			if !run.CancelRequested || run.CancellationFailure == nil || *run.CancellationFailure != resourceTimedOut ||
				state.Resources == nil || state.Resources.Entries["mock-request"].State != "timed_out" {
				t.Fatalf("poll did not persist both timeout states: %+v, %+v", run, state.Resources)
			}
			if test.state == "accepted" {
				if run.State != "accepted" || run.LogsComplete || len(mail.Requests) != 1 ||
					mail.Requests[0].ID != run.ID || !mail.Requests[0].CancelRequested || mail.Requests[0].CancellationFailure == nil {
					t.Fatalf("accepted child must be stopped by its worker: %+v, %+v", run, mail.Requests)
				}
			} else if run.State != "failed" || !run.LogsComplete || run.AcceptedAt != nil || len(mail.Requests) != 0 {
				t.Fatalf("queued child must fail without delivery: %+v, %+v", run, mail.Requests)
			}
		})
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestPoolDeploymentRequiresGraphFingerprint(t *testing.T) {
	s := mockService(t)
	tenant := s.config.tenantByID["orchard"]
	poll := PollRequest{MachineName: "orchard-box", Capabilities: []string{deploymentCapability}}
	if _, err := s.poll(poll); err != nil {
		t.Fatal(err)
	}
	request := DeployRequest{MachineName: poll.MachineName, TaskID: "job", RequestID: "disabled", RegisterGraph: true}
	source := DeploymentSource{SourceID: "mock-source"}
	_, err := s.putDeployment(s.store.states[tenant.ID], tenant, "operator", request, source)
	if failure, ok := err.(*apiFault); !ok || failure.status != http.StatusBadRequest {
		t.Fatalf("graph registration outside a pull pool: %v", err)
	}
	tenant.ServerMachine = "orchestrator"
	tenant.Pools[0].PullSubgraphs = true
	s.config.tenantByID[tenant.ID] = tenant
	for _, test := range []struct{ id, fingerprint, state string }{
		{"missing", "", "failed"}, {"reported", "compiled", "ready"},
	} {
		var job Deployment
		if err := s.store.change(tenant.ID, func(state *tenantState) error {
			var err error
			request.RequestID = test.id
			job, err = s.putDeployment(state, tenant, "operator", request, source)
			return err
		}); err != nil {
			t.Fatal(err)
		}
		mail, err := s.poll(poll)
		if err != nil || len(mail.Deployments) != 1 || !mail.Deployments[0].RegisterGraph {
			t.Fatalf("deployment did not request a registered graph: %+v, %v", mail.Deployments, err)
		}
		receipt, err := s.reportDeployment(job.ID, DeploymentReport{
			MachineName: poll.MachineName, State: "ready", Source: job.Source,
			Task: &Task{ID: "job", GraphFingerprint: test.fingerprint, CanRun: true},
		})
		if err != nil || receipt.State != test.state {
			t.Fatalf("fingerprint %q gave state %q, want %q: %v", test.fingerprint, receipt.State, test.state, err)
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestPoolChildBindingAndReleaseSurviveRetryAndRestart(t *testing.T) {
	s := mockService(t)
	tenant := s.config.tenantByID["orchard"]
	tenant.ServerMachine = "orchard-box"
	tenant.ResourceServerURL = "http://127.0.0.1:5184"
	tenant.Pools = append(tenant.Pools, poolConfig{
		Pool: Pool{ID: "workers"}, PullSubgraphs: true,
		MachineNames: []string{"worker-a", "worker-b", "worker-old"},
	})
	s.config.tenantByID[tenant.ID] = tenant
	for _, name := range append(tenant.Pools[1].MachineNames, "unlisted") {
		s.config.assignments[name] = assignment{tenant.ID, "workers"}
	}
	parentID := seedRun(t, s, tenant.ID)
	if err := s.store.change(tenant.ID, func(state *tenantState) error {
		parent := state.Runs[parentID]
		parent.LocalRunID = "parent"
		state.Runs[parentID] = parent
		state.Machines[tenant.ServerMachine] = Machine{
			TenantID: tenant.ID, PoolID: "pool", MachineName: tenant.ServerMachine, Capabilities: []string{mutexCapability},
		}
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	owner := ChildAccessRequest{MachineName: tenant.ServerMachine, ParentLocalRunID: "parent"}
	create := func(child string, deadline *time.Time) ChildRequest {
		t.Helper()
		payload, err := json.Marshal(map[string]any{
			"parent_run_id": "parent", "node_id": "node", "invocation_id": child, "child_run_id": child,
			"root_graph_fingerprint": "root", "graph_fingerprint": "child", "mutation_path": []string{"child"},
			"input": map[string]int{"value": 1}, "target": "pool:workers",
			"resource_admission": map[string]any{"queue_deadline_utc": deadline},
		})
		if err != nil {
			t.Fatal(err)
		}
		return ChildRequest{MachineName: owner.MachineName, ParentLocalRunID: owner.ParentLocalRunID,
			TargetMachineName: "pool:workers", TaskID: "job", Subgraph: payload}
	}
	createQueued := func(request ChildRequest) RemoteRun {
		t.Helper()
		run, err := s.createChild(request)
		if err != nil || run.State != "queued" || run.MachineName != "" {
			t.Fatalf("queue = %+v, %v", run, err)
		}
		return run
	}
	poll := func(name, fingerprint string) (PollReply, error) {
		return s.poll(PollRequest{MachineName: name, HostVersion: "mock",
			Capabilities: []string{mutexCapability, subgraphCapability},
			Tasks:        []Task{{ID: "job", Name: "Mock job", CanRun: true, GraphFingerprint: fingerprint}},
		})
	}
	assertPoll := func(name, fingerprint, id string) {
		t.Helper()
		reply, err := poll(name, fingerprint)
		if err != nil {
			t.Fatal(err)
		}
		if id == "" {
			if len(reply.Requests) != 0 {
				t.Fatalf("%s received an unexpected delivery: %+v", name, reply.Requests)
			}
			return
		}
		if len(reply.Requests) != 1 || reply.Requests[0].ID != id {
			t.Fatalf("%s delivery = %+v, want %s", name, reply.Requests, id)
		}
		var header subgraphHeader
		if err := json.Unmarshal(reply.Requests[0].Subgraph, &header); err != nil || header.Target != name {
			t.Fatalf("bound target = %s, %v", header.Target, err)
		}
	}

	firstRequest := create("first", nil)
	first := createQueued(firstRequest)
	assertPoll("worker-old", "old-root", "")
	assertPoll("unlisted", "root", "")
	claims := make(chan string, 2)
	for _, worker := range []string{"worker-a", "worker-b"} {
		go func() {
			reply, err := poll(worker, "root")
			if err != nil || len(reply.Requests) > 1 || len(reply.Requests) == 1 && reply.Requests[0].ID != first.ID {
				t.Errorf("%s claim = %+v, %v", worker, reply.Requests, err)
			}
			if len(reply.Requests) == 1 {
				claims <- worker
			} else {
				claims <- ""
			}
		}()
	}
	worker, other := <-claims, <-claims
	if worker == "" {
		worker, other = other, worker
	}
	if worker == "" || other != "" {
		t.Fatalf("expected exactly one claim, got %q and %q", worker, other)
	}
	swapped := "worker-b"
	if worker == swapped {
		swapped = "worker-a"
	}
	assertPoll(worker, "root", first.ID)
	retry, err := s.createChild(firstRequest)
	if err != nil || retry.ID != first.ID || retry.MachineName != worker {
		t.Fatalf("repeat create = %+v, %v", retry, err)
	}

	second := createQueued(create("second", nil))
	assertPoll(worker, "root", first.ID)
	assertPoll(swapped, "root", second.ID)
	third := createQueued(create("third", nil))
	if _, err := s.report(second.ID, ReportRequest{MachineName: swapped, State: "failed", LogsComplete: true}); err != nil {
		t.Fatal(err)
	}
	assertPoll(swapped, "root", "")
	var archive bytes.Buffer
	writer := zip.NewWriter(&archive)
	entry, err := writer.Create("sessions/session.jsonl")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := entry.Write([]byte("{\"type\":\"mock\"}\n")); err != nil {
		t.Fatal(err)
	}
	if err := writer.Close(); err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(archive.Bytes())
	digest := hex.EncodeToString(sum[:])
	evidence := "/api/agent/automation/pool-evidence/" + first.ID
	uploadRequest := func(machine string, content []byte) *http.Request {
		query := url.Values{"machine_name": {machine}, "sha256": {digest}}
		return httptest.NewRequest(http.MethodPost, evidence+"/archive?"+query.Encode(), bytes.NewReader(content))
	}
	send := func(req *http.Request) *httptest.ResponseRecorder {
		reply := httptest.NewRecorder()
		s.serve(reply, req)
		return reply
	}
	upload := func(content []byte) *httptest.ResponseRecorder {
		return send(uploadRequest(worker, content))
	}
	cleanup := func(machine, hash string) *httptest.ResponseRecorder {
		t.Helper()
		content, err := json.Marshal(map[string]string{"machine_name": machine, "archive_sha256": hash})
		if err != nil {
			t.Fatal(err)
		}
		return send(httptest.NewRequest(http.MethodPost, evidence+"/cleanup", bytes.NewReader(content)))
	}
	if reply := cleanup(worker, digest); reply.Code != http.StatusConflict {
		t.Fatalf("cleanup before archive: %d %s", reply.Code, reply.Body)
	}
	oversized := uploadRequest(worker, archive.Bytes())
	oversized.ContentLength = maxPoolArchiveSize + 1
	if reply := send(oversized); reply.Code != http.StatusBadRequest {
		t.Fatalf("oversized archive: %d %s", reply.Code, reply.Body)
	}
	corrupt := bytes.Clone(archive.Bytes())
	corrupt[0] ^= 1
	if reply := upload(corrupt); reply.Code != http.StatusConflict {
		t.Fatalf("corrupted archive: %d %s", reply.Code, reply.Body)
	}
	for _, machine := range []string{owner.MachineName, swapped} {
		if reply := send(uploadRequest(machine, archive.Bytes())); reply.Code != http.StatusForbidden {
			t.Fatalf("archive from %s: %d %s", machine, reply.Code, reply.Body)
		}
	}
	var receipt poolArchiveReceipt
	reply := upload(archive.Bytes())
	if err := json.Unmarshal(reply.Body.Bytes(), &receipt); reply.Code != http.StatusOK || err != nil ||
		receipt != (poolArchiveReceipt{SHA256: digest, Size: int64(archive.Len())}) {
		t.Fatalf("archive receipt: %d %s (%v)", reply.Code, reply.Body, err)
	}
	assertPoll(worker, "root", first.ID)

	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	assertPoll(worker, "root", first.ID)
	reply = upload(archive.Bytes())
	var retriedArchive poolArchiveReceipt
	if err := json.Unmarshal(reply.Body.Bytes(), &retriedArchive); reply.Code != http.StatusOK || err != nil || retriedArchive != receipt {
		t.Fatalf("archive retry after restart: %d %s (%v)", reply.Code, reply.Body, err)
	}
	if err := os.Remove(s.store.poolArchivePath(first, digest)); err != nil {
		t.Fatal(err)
	}
	if reply := cleanup(worker, digest); reply.Code != http.StatusConflict {
		t.Fatalf("cleanup with missing archive: %d %s", reply.Code, reply.Body)
	}
	if reply := upload(archive.Bytes()); reply.Code != http.StatusOK {
		t.Fatalf("recover missing archive: %d %s", reply.Code, reply.Body)
	}
	for _, machine := range []string{owner.MachineName, swapped} {
		if reply := cleanup(machine, digest); reply.Code != http.StatusForbidden {
			t.Fatalf("cleanup from %s: %d %s", machine, reply.Code, reply.Body)
		}
	}
	reply = cleanup(worker, digest)
	var cleaned RemoteRun
	if err := json.Unmarshal(reply.Body.Bytes(), &cleaned); reply.Code != http.StatusOK || err != nil ||
		cleaned.ArchiveSHA256 != digest || terminal(cleaned.State) {
		t.Fatalf("cleanup receipt before terminal: %d %s (%v)", reply.Code, reply.Body, err)
	}
	assertPoll(worker, "root", first.ID)
	if _, err := s.report(first.ID, ReportRequest{MachineName: worker, State: "failed"}); err != nil {
		t.Fatal(err)
	}
	assertPoll(worker, "root", first.ID)
	released, err := s.report(first.ID, ReportRequest{MachineName: worker, State: "failed", LogsComplete: true})
	if err != nil {
		t.Fatal(err)
	}
	assertPoll(worker, "root", third.ID)
	reply = cleanup(worker, digest)
	var repeated RemoteRun
	if err := json.Unmarshal(reply.Body.Bytes(), &repeated); reply.Code != http.StatusOK || err != nil ||
		repeated.ArchiveSHA256 != digest || repeated.Revision != released.Revision {
		t.Fatalf("cleanup retry after release: %d %s (%v)", reply.Code, reply.Body, err)
	}
	if reply := cleanup(worker, strings.Repeat("e", 64)); reply.Code != http.StatusConflict {
		t.Fatalf("conflicting cleanup receipt: %d %s", reply.Code, reply.Body)
	}

	past := time.Now().Add(-time.Minute)
	expired, err := s.createChild(create("expired", &past))
	if err != nil || expired.State != "failed" {
		t.Fatalf("create expired child = %+v, %v", expired, err)
	}
	assertPoll("worker-old", "root", "")
	result, err := s.getChild(expired.ID, owner)
	if err != nil || result.State != "failed" || result.MachineName != "" || result.CancellationFailure == nil {
		t.Fatalf("expired child = %+v, %v", result, err)
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestPoolArchiveWithInvalidEntryPathHasNoReceipt(t *testing.T) {
	s := mockService(t)
	const tenant, machine = "orchard", "orchard-box"
	id := seedRun(t, s, tenant)
	if err := s.store.change(tenant, func(state *tenantState) error {
		run := state.Runs[id]
		accepted := time.Now().UTC()
		run.PullFromPool, run.AcceptedAt = true, &accepted
		state.Runs[id] = run
		return nil
	}); err != nil {
		t.Fatal(err)
	}

	var archive bytes.Buffer
	zipWriter := zip.NewWriter(&archive)
	entry, err := zipWriter.Create("sessions/../mock.jsonl")
	if err != nil {
		t.Fatal(err)
	}
	if _, err := entry.Write([]byte("{\"type\":\"mock\"}\n")); err != nil {
		t.Fatal(err)
	}
	if err := zipWriter.Close(); err != nil {
		t.Fatal(err)
	}
	sum := sha256.Sum256(archive.Bytes())
	digest := hex.EncodeToString(sum[:])
	query := url.Values{"machine_name": {machine}, "sha256": {digest}}
	request := httptest.NewRequest(http.MethodPost,
		"/api/agent/automation/pool-evidence/"+id+"/archive?"+query.Encode(), bytes.NewReader(archive.Bytes()))
	reply := httptest.NewRecorder()
	s.serve(reply, request)
	var receipt poolArchiveReceipt
	if err := json.Unmarshal(reply.Body.Bytes(), &receipt); reply.Code != http.StatusBadRequest || err != nil || receipt != (poolArchiveReceipt{}) {
		t.Fatalf("invalid archive path must give HTTP 400 without a receipt: HTTP %d %s (%v)", reply.Code, reply.Body, err)
	}
	if receipt := s.store.states[tenant].Runs[id].ReceivedArchive; receipt != nil {
		t.Fatalf("invalid archive path left a live receipt: %+v", receipt)
	}
	stored := readResourceState(t, s, tenant).Runs[id]
	if stored.ReceivedArchive != nil {
		t.Fatalf("invalid archive path left a persisted receipt: %+v", stored.ReceivedArchive)
	}
	if _, err := os.Stat(s.store.poolArchivePath(stored, digest)); !os.IsNotExist(err) {
		t.Fatalf("invalid archive must not be installed: stat error = %v", err)
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestParentPoolEvidenceRoutesReturnNotFound(t *testing.T) {
	s := mockService(t)
	const prefix = "/internal/automation/children"
	for _, action := range []string{"archive", "release"} {
		reply := httptest.NewRecorder()
		request := httptest.NewRequest(http.MethodPost, prefix+"/mock-child/"+action, strings.NewReader("{}"))
		s.serve(reply, request)
		if reply.Code != http.StatusNotFound {
			t.Errorf("parent %s endpoint: %d %s", action, reply.Code, reply.Body)
		}
	}
}
