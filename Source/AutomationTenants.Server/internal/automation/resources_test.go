package automation

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func postResource(t *testing.T, s *service, action string, message resourceMessage, status int) resourceReply {
	t.Helper()
	data, err := json.Marshal(message)
	if err != nil {
		t.Fatal(err)
	}
	reply := httptest.NewRecorder()
	s.serve(reply, httptest.NewRequest(http.MethodPost, "/api/agent/automation/resources/"+action, bytes.NewReader(data)))
	if reply.Code != status {
		t.Fatalf("%s got HTTP %d, want %d: %s", action, reply.Code, status, reply.Body)
	}
	var value resourceReply
	if status == http.StatusOK || status == http.StatusConflict && message.TenantID != "" {
		if err := json.Unmarshal(reply.Body.Bytes(), &value); err != nil {
			t.Fatalf("%s response: %v", action, err)
		}
	}
	return value
}

func resourceAcquire(id string, rules ...resourceRule) resourceMessage {
	if rules == nil {
		rules = []resourceRule{}
	}
	return resourceMessage{TenantID: "orchard", MachineName: "orchard-box",
		Request: &resourceRequest{RequestID: id, RunID: "run-" + id, Rules: rules}}
}

func resourceAction(request resourceMessage) resourceMessage {
	return resourceMessage{TenantID: request.TenantID, MachineName: request.MachineName,
		RequestID: request.Request.RequestID}
}

func requireResourceState(t *testing.T, reply resourceReply, state string) {
	t.Helper()
	if reply.State != state {
		t.Fatalf("resource state = %+v, want %s", reply, state)
	}
}

func requireResourceError(t *testing.T, reply resourceReply, code string) {
	t.Helper()
	if reply.Error == nil || reply.Error.Code != code {
		t.Fatalf("resource error = %+v, want %s", reply.Error, code)
	}
}

// Anchor: Docs/automation-tenants-server.md#tenant-resource-pools
func TestMachineResourceQueueAndDelegation(t *testing.T) {
	s := mockService(t)
	s.config.assignments["child-box"] = assignment{"orchard", "pool"}
	local, global := resourceRule{"fixture.local", 1}, resourceRule{"fixture.global", 1}
	parent := resourceAcquire("parent", local, global)
	parent.RemoteRunID = seedRun(t, s, "orchard")
	grant := postResource(t, s, "acquire", parent, 200)
	requireResourceState(t, grant, "granted")
	waiter := resourceAcquire("waiter", local)
	requireResourceState(t, postResource(t, s, "acquire", waiter, 200), "pending")
	other := resourceAcquire("other", local)
	other.MachineName = "child-box"
	requireResourceState(t, postResource(t, s, "acquire", other, 200), "granted")

	// A restart must preserve per-machine queues and apply the explicit shared key.
	s.config.Tenants[0].GlobalResourceKeys = []string{"FIXTURE.global"}
	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	requireResourceState(t, postResource(t, s, "state", resourceAction(other), 200), "granted")
	waiting := postResource(t, s, "state", resourceAction(waiter), 200)
	requireResourceState(t, waiting, "pending")
	if len(waiting.Waiting) != 1 || waiting.Waiting[0].Used != 1 {
		t.Fatalf("wrong machine usage: %+v", waiting)
	}
	shared := resourceAcquire("shared", global)
	shared.MachineName = other.MachineName
	requireResourceState(t, postResource(t, s, "acquire", shared, 200), "pending")
	child := resourceAcquire("child", local, global)
	child.MachineName = other.MachineName
	child.Request.ParentContext = grant.Context
	child.RemoteRunID = seedResourceChild(t, s, parent.RemoteRunID, parent, child, grant.Context).ID
	blocked := postResource(t, s, "acquire", child, 200)
	requireResourceState(t, blocked, "pending")
	if len(blocked.Waiting) != 1 || blocked.Waiting[0].Key != local.Key {
		t.Fatalf("child must inherit only global rule: %+v", blocked)
	}
	requireResourceState(t, postResource(t, s, "release", resourceAction(other), 200), "released")
	requireResourceState(t, postResource(t, s, "state", resourceAction(child), 200), "granted")
	requireResourceState(t, postResource(t, s, "state", resourceAction(waiter), 200), "pending")
}

// Anchor: Docs/automation-tenants-server.md#tenant-resource-pools
func TestNamedChildTimeoutPersistsRunAndResourceBeforeLateAcquire(t *testing.T) {
	s := mockService(t)
	deadline := time.Now().Add(-time.Minute)
	child, access := seedExpiredChild(t, s, deadline, nil)
	result, err := s.getChild(child.ID, access)
	if err != nil || result.State != "failed" || !result.LogsComplete || !result.CancelRequested ||
		result.CancellationFailure == nil || *result.CancellationFailure != resourceTimedOut {
		t.Fatalf("expired child = %+v, %v", result, err)
	}
	persisted := readResourceState(t, s, child.TenantID)
	entry := persisted.Resources.Entries["mock-request"]
	if run := persisted.Runs[child.ID]; run.Revision != result.Revision || run.State != "failed" ||
		entry.State != "timed_out" || entry.RemoteRunID != child.ID {
		t.Fatalf("expected the child and timeout barrier in one persisted state, got %+v and %+v", run, entry)
	}
	late := resourceAcquire("mock-request")
	late.RemoteRunID, late.Request.RunID, late.Request.Deadline = child.ID, child.ChildRunID, &deadline
	reply := postResource(t, s, "acquire", late, http.StatusOK)
	requireResourceState(t, reply, "timed_out")
	requireResourceError(t, reply, "mutex_queue_timeout")
	late.Request.Deadline = nil
	reply = postResource(t, s, "acquire", late, http.StatusConflict)
	requireResourceError(t, reply, "mutex_request_changed")
}

// Anchor: Docs/automation-tenants-server.md#tenant-resource-pools
func TestChildDeadlinePreservesAdmissionOrExecution(t *testing.T) {
	for _, test := range []struct{ name, lease, state, localID string }{
		{name: "granted", lease: "granted", state: "accepted"},
		{name: "releasing", lease: "releasing", state: "accepted"},
		{name: "released", lease: "released", state: "accepted"},
		{name: "local record", state: "accepted", localID: "mock-local"},
		{name: "running", state: "running"},
		{name: "review", state: "awaiting_review"},
		{name: "terminal", state: "succeeded"},
	} {
		t.Run(test.name, func(t *testing.T) {
			s := mockService(t)
			child, access := seedExpiredChild(t, s, time.Now().Add(-time.Minute), func(run *RemoteRun, state *tenantState) {
				run.State, run.LocalRunID = test.state, test.localID
				accepted := run.CreatedAt
				run.AcceptedAt = &accepted
				if test.lease != "" {
					state.Resources = &resourceLedger{}
					state.Resources.add(resourceEntry{Request: resourceRequest{RequestID: "mock-request", RunID: run.ChildRunID},
						Owner: run.MachineName, RemoteRunID: run.ID, State: test.lease})
				}
			})
			got, err := s.getChild(child.ID, access)
			if err != nil || got.State != child.State || got.LocalRunID != child.LocalRunID || got.Revision != child.Revision || got.CancelRequested {
				t.Fatalf("deadline changed the child delivery: %+v, %v", got, err)
			}
			persisted := readResourceState(t, s, child.TenantID)
			if test.lease == "" && persisted.Resources != nil || test.lease != "" && persisted.Resources.Entries["mock-request"].State != test.lease {
				t.Fatalf("deadline changed the resource ledger: %+v", persisted.Resources)
			}
		})
	}
}

func seedExpiredChild(t *testing.T, s *service, deadline time.Time, configure func(*RemoteRun, *tenantState)) (RemoteRun, ChildAccessRequest) {
	t.Helper()
	const tenant, machine, parentLocal = "orchard", "orchard-box", "mock-parent"
	parentID := seedRun(t, s, tenant)
	payload, err := json.Marshal(map[string]any{
		"resource_admission": map[string]any{"request_id": "mock-request", "queue_deadline_utc": deadline},
	})
	if err != nil {
		t.Fatal(err)
	}
	child := RemoteRun{ID: strings.Repeat("b", 32), TenantID: tenant, PoolID: "pool", MachineName: machine,
		TaskID: "job", Source: "cloud", ParentRunID: parentID, RootRunID: parentID, ChildRunID: "mock-child",
		State: "queued", Subgraph: payload, Revision: 1, CreatedAt: deadline.Add(-time.Minute)}
	if err := s.store.change(tenant, func(state *tenantState) error {
		parent := state.Runs[parentID]
		parent.LocalRunID = parentLocal
		state.Runs[parentID] = parent
		if configure != nil {
			configure(&child, state)
		}
		state.Runs[child.ID] = child
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	return child, ChildAccessRequest{MachineName: machine, ParentLocalRunID: parentLocal}
}

func readResourceState(t *testing.T, s *service, tenant string) tenantState {
	t.Helper()
	data, err := os.ReadFile(s.store.stateFile(tenant))
	if err != nil {
		t.Fatal(err)
	}
	var state tenantState
	if err := json.Unmarshal(data, &state); err != nil {
		t.Fatal(err)
	}
	return state
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceGroupedAdmissionPreservesPerKeyFIFOAndCapacity(t *testing.T) {
	s := mockService(t)
	a, b, c := resourceRule{"a", 1}, resourceRule{"b", 2}, resourceRule{"c", 1}
	first := resourceAcquire("first", a, resourceRule{"A", 1})
	group := resourceAcquire("group", b, a)
	behind := resourceAcquire("behind", b)
	disjoint := resourceAcquire("disjoint", c)
	acquire := func(request resourceMessage) resourceReply { return postResource(t, s, "acquire", request, 200) }
	requireResourceState(t, acquire(first), "granted")
	wait := acquire(group)
	requireResourceState(t, wait, "pending")
	if len(wait.Waiting) != 1 || wait.Waiting[0] != (resourceWait{a, 1, false}) {
		t.Fatalf("group waiting = %+v, want saturated a only", wait.Waiting)
	}
	wait = acquire(behind)
	requireResourceState(t, wait, "pending")
	if len(wait.Waiting) != 1 || wait.Waiting[0] != (resourceWait{b, 0, true}) {
		t.Fatalf("later request waiting = %+v, want unused b reserved in FIFO", wait.Waiting)
	}
	requireResourceState(t, acquire(disjoint), "granted")
	for _, test := range []struct {
		id, code string
		rules    []resourceRule
	}{
		{"bad-capacity", "mutex_limit_invalid", []resourceRule{{"invalid", 0}}},
		{"bad-duplicate", "mutex_limit_conflict", []resourceRule{a, {"A", 2}}},
		{"active-conflict", "mutex_limit_conflict", []resourceRule{{"A", 2}}},
		{"pending-conflict", "mutex_limit_conflict", []resourceRule{{"B", 1}}},
		{"group", "mutex_request_changed", []resourceRule{a}},
	} {
		requireResourceError(t, postResource(t, s, "acquire", resourceAcquire(test.id, test.rules...), 409), test.code)
	}
	requireResourceState(t, postResource(t, s, "release", resourceAction(first), 200), "released")
	requireResourceState(t, postResource(t, s, "state", resourceAction(group), 200), "granted")
	requireResourceState(t, postResource(t, s, "state", resourceAction(behind), 200), "granted")
	requireResourceState(t, acquire(resourceAcquire("third-b", b)), "pending")
}

// Anchor: Docs/automation-tenants-server.md
func TestTenantResourceIsolationForMachineWithMultipleMemberships(t *testing.T) {
	s := mockService(t)
	s.store.memberships["orchard-box"] = []assignment{{"orchard", "pool"}, {"meadow", "pool"}}
	first := resourceAcquire("same-id", resourceRule{"shared-key", 1})
	second := resourceAcquire("same-id", resourceRule{"shared-key", 3})
	second.TenantID = "meadow"
	one := postResource(t, s, "acquire", first, 200)
	two := postResource(t, s, "acquire", second, 200)
	requireResourceState(t, one, "granted")
	requireResourceState(t, two, "granted")
	if one.Context.CoordinatorID == two.Context.CoordinatorID {
		t.Fatal("tenant lease identities must be independent")
	}
	local := resourceAcquire("local", resourceRule{"shared-key", 1})
	local.TenantID = ""
	requireResourceState(t, postResource(t, s, "acquire", local, 200), "pending")
	postResource(t, s, "list", resourceMessage{MachineName: local.MachineName}, 200)
	requireResourceState(t, postResource(t, s, "release", resourceAction(local), 200), "cancelled")
	forged := resourceAcquire("foreign-parent")
	forged.TenantID = second.TenantID
	forged.Request.ParentContext = one.Context
	requireResourceError(t, postResource(t, s, "acquire", forged, 409), "mutex_parent_missing")
	crossMachine := resourceMessage{TenantID: "orchard", MachineName: "meadow-box"}
	postResource(t, s, "list", crossMachine, 403)
	oneRelease := resourceAction(first)
	oneRelease.Context = two.Context
	requireResourceError(t, postResource(t, s, "release", oneRelease, 409), "mutex_context_mismatch")
}

// Anchor: Docs/automation-tenants-server.md
func TestRemoteResourceUsesDispatchTenant(t *testing.T) {
	s := mockService(t)
	s.store.memberships["meadow-box"] = []assignment{{"orchard", "pool"}, {"meadow", "pool"}}
	request := resourceAcquire("dispatched", resourceRule{"slot", 1})
	request.MachineName = "meadow-box"
	request.RemoteRunID = seedRun(t, s, "meadow")
	request.TenantID = ""
	requireResourceState(t, postResource(t, s, "acquire", request, 200), "granted")
	query := resourceAction(request)
	query.TenantID = "meadow"
	requireResourceState(t, postResource(t, s, "state", query, 200), "granted")
	query.TenantID = "orchard"
	requireResourceState(t, postResource(t, s, "state", query, 200), "missing")
	query.RemoteRunID = request.RemoteRunID
	postResource(t, s, "release", query, 403)
	query.RemoteRunID = strings.Repeat("f", 32)
	postResource(t, s, "release", query, 404)
}

// Anchor: Docs/automation-tenants-server.md
func TestFirstLocalResourceAdmissionUsesTheTaskTenant(t *testing.T) {
	s := mockService(t)
	s.store.memberships["orchard-box"] = []assignment{{"orchard", "pool"}, {"meadow", "pool"}}
	meadow := s.config.tenantByID["meadow"]
	meadow.Tasks = []TaskDefinition{{ID: "mock-meadow-task", Name: "Mock meadow task"}}
	s.config.tenantByID["meadow"] = meadow

	request := resourceAcquire("local-first", resourceRule{"slot", 1})
	request.TenantID = ""
	request.LocalRunID, request.TaskID = "mock-local-run", meadow.Tasks[0].ID
	grant := postResource(t, s, "acquire", request, http.StatusOK)
	requireResourceState(t, grant, "granted")

	query := resourceAction(request)
	query.TenantID = "orchard"
	requireResourceState(t, postResource(t, s, "state", query, http.StatusOK), "missing")
	query.TenantID = "meadow"
	held := postResource(t, s, "state", query, http.StatusOK)
	if held.Context == nil || grant.Context == nil || *held.Context != *grant.Context {
		t.Fatalf("local run's lease was not assigned to its task tenant: %+v", held)
	}
}

func seedResourceChild(t *testing.T, s *service, parentID string, parentResource, childResource resourceMessage,
	context *resourceContext) RemoteRun {
	t.Helper()
	payload, err := json.Marshal(map[string]any{
		"parent_run_id": parentResource.Request.RunID, "parent_resource_context": context,
	})
	if err != nil {
		t.Fatal(err)
	}
	now := time.Now().UTC()
	child := RemoteRun{ID: strings.Repeat("b", 32), ParentRunID: parentID, RootRunID: parentID,
		ChildRunID: childResource.Request.RunID, MachineName: childResource.MachineName, PoolID: "pool",
		Source: "cloud", State: "accepted", AcceptedAt: &now, Subgraph: payload, TenantID: "orchard"}
	if err := s.store.change("orchard", func(state *tenantState) error {
		state.Runs[child.ID] = child
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	return child
}

// Anchor: Docs/automation-tenants-server.md#tenant-resource-pools
func TestCrossMachineChildCanOnlyInheritTheLeaseInItsDelivery(t *testing.T) {
	s := mockService(t)
	s.config.assignments["child-box"] = assignment{"orchard", "pool"}
	parentID := seedRun(t, s, "orchard")
	rule := resourceRule{"mock-slot", 2}
	parentA := resourceAcquire("parent-lease-a", rule)
	parentB := resourceAcquire("parent-lease-b", rule)
	parentA.RemoteRunID, parentB.RemoteRunID = parentID, parentID
	parentB.Request.RunID = parentA.Request.RunID
	grantA := postResource(t, s, "acquire", parentA, http.StatusOK)
	grantB := postResource(t, s, "acquire", parentB, http.StatusOK)
	requireResourceState(t, grantA, "granted")
	requireResourceState(t, grantB, "granted")
	if grantA.Context == nil || grantB.Context == nil || *grantA.Context == *grantB.Context {
		t.Fatalf("expected two distinct parent lease contexts: A=%+v B=%+v", grantA.Context, grantB.Context)
	}

	child := resourceAcquire("child-lease", rule)
	child.MachineName = "child-box"
	parent := postAgentRunReport(t, s, parentID, ReportRequest{
		MachineName: parentA.MachineName, State: "running", LocalRunID: parentA.Request.RunID,
	})
	capabilities := []string{mutexCapability, subgraphCapability}
	if _, err := s.poll(PollRequest{MachineName: parent.MachineName, Capabilities: capabilities}); err != nil {
		t.Fatal(err)
	}
	worker := PollRequest{MachineName: child.MachineName, Capabilities: capabilities, Tasks: []Task{
		{ID: parent.TaskID, Name: "Mock job", CanRun: true, GraphFingerprint: "mock-root"},
	}}
	if _, err := s.poll(worker); err != nil {
		t.Fatal(err)
	}
	payload, err := json.Marshal(subgraphHeader{
		ParentRunID: parent.LocalRunID, NodeID: "mock-node", InvocationID: "mock-invocation",
		ChildRunID: child.Request.RunID, RootGraphFingerprint: "mock-root", GraphFingerprint: "mock-child",
		MutationPath: []string{"mock-child"}, Input: json.RawMessage(`{"value":1}`),
		Target: child.MachineName, ParentResourceContext: grantA.Context,
	})
	if err != nil {
		t.Fatal(err)
	}
	queued, err := s.createChild(ChildRequest{
		MachineName: parent.MachineName, ParentLocalRunID: parent.LocalRunID,
		TargetMachineName: child.MachineName, TaskID: parent.TaskID, Subgraph: payload,
	})
	if err != nil || queued.State != "queued" {
		t.Fatalf("queue child: %+v, %v", queued, err)
	}
	child.RemoteRunID = queued.ID
	child.Request.ParentContext = grantA.Context
	requireResourceError(t, postResource(t, s, "acquire", child, http.StatusConflict), "mutex_delegation_missing")

	delivery, err := s.poll(worker)
	if err != nil || len(delivery.Requests) != 1 || delivery.Requests[0].ID != queued.ID {
		t.Fatalf("poll for queued child: %+v, %v", delivery.Requests, err)
	}
	child.Request.ParentContext = grantB.Context
	requireResourceError(t, postResource(t, s, "acquire", child, http.StatusConflict), "mutex_delegation_missing")

	child.Request.ParentContext = grantA.Context
	requireResourceState(t, postResource(t, s, "acquire", child, http.StatusOK), "granted")
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceChildrenInheritAndKeepParentReleasingUntilLastChild(t *testing.T) {
	for _, acrossMachines := range []bool{false, true} {
		t.Run(fmt.Sprint("delegated=", acrossMachines), func(t *testing.T) {
			s := mockService(t)
			s.config.assignments["child-box"] = assignment{"orchard", "pool"}
			parentID := seedRun(t, s, "orchard")
			rule := resourceRule{"parent-key", 1}
			parent := resourceAcquire("parent", rule)
			parent.RemoteRunID = parentID
			inherited := postResource(t, s, "acquire", parent, 200).Context
			if inherited == nil {
				t.Fatal("parent was not granted")
			}
			child := resourceAcquire("child", rule, resourceRule{"child-key", 1})
			child.Request.ParentContext = inherited
			if acrossMachines {
				child.MachineName = "child-box"
				requireResourceError(t, postResource(t, s, "acquire", child, 409), "mutex_delegation_missing")
				child.RemoteRunID = seedResourceChild(t, s, parentID, parent, child, inherited).ID
			}
			requireResourceState(t, postResource(t, s, "acquire", child, 200), "granted")
			sibling := resourceAcquire("sibling", rule)
			sibling.Request.ParentContext = inherited
			requireResourceState(t, postResource(t, s, "acquire", sibling, 200), "granted")
			waiter := resourceAcquire("waiter", rule)
			requireResourceState(t, postResource(t, s, "acquire", waiter, 200), "pending")
			requireResourceState(t, postResource(t, s, "release", resourceAction(parent), 200), "releasing")
			requireResourceState(t, postResource(t, s, "state", resourceAction(waiter), 200), "pending")
			lateChild := resourceAcquire("late-child", rule)
			lateChild.Request.ParentContext = inherited
			requireResourceError(t, postResource(t, s, "acquire", lateChild, 409), "mutex_parent_missing")
			if acrossMachines {
				foreignRelease := resourceAction(child)
				foreignRelease.MachineName, foreignRelease.ParentContext = "orchard-box", inherited
				requireResourceError(t, postResource(t, s, "release", foreignRelease, 409), "mutex_owner_mismatch")
				list := postResource(t, s, "list", resourceMessage{MachineName: "child-box", TenantID: "orchard"}, 200)
				if len(list.Leases) != 1 || list.Leases[0].RequestID != child.Request.RequestID {
					t.Fatalf("list must show leases belonging to the caller: %+v", list.Leases)
				}
			}
			requireResourceState(t, postResource(t, s, "release", resourceAction(child), 200), "released")
			requireResourceState(t, postResource(t, s, "state", resourceAction(parent), 200), "releasing")
			requireResourceState(t, postResource(t, s, "release", resourceAction(sibling), 200), "released")
			requireResourceState(t, postResource(t, s, "state", resourceAction(parent), 200), "released")
			requireResourceState(t, postResource(t, s, "state", resourceAction(waiter), 200), "granted")
		})
	}
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceRestartRestoresGrantedReleasingAndPendingInPlace(t *testing.T) {
	s := mockService(t)
	rule := resourceRule{"slot", 1}
	parent := resourceAcquire("parent", rule)
	grant := postResource(t, s, "acquire", parent, 200)
	child := resourceAcquire("child")
	child.Request.ParentContext = grant.Context
	childGrant := postResource(t, s, "acquire", child, 200)
	requireResourceState(t, childGrant, "granted")
	requireResourceState(t, postResource(t, s, "release", resourceAction(parent), 200), "releasing")
	first := resourceAcquire("first-waiter", rule)
	requireResourceState(t, postResource(t, s, "acquire", first, 200), "pending")

	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	restoredParent := postResource(t, s, "state", resourceAction(parent), 200)
	requireResourceState(t, restoredParent, "releasing")
	restoredChild := postResource(t, s, "state", resourceAction(child), 200)
	requireResourceState(t, restoredChild, "granted")
	if *restoredParent.Context != *grant.Context || *restoredChild.Context != *childGrant.Context {
		t.Fatal("restart changed a live resource context")
	}
	second := resourceAcquire("second-waiter", rule)
	requireResourceState(t, postResource(t, s, "acquire", second, 200), "pending")
	requireResourceState(t, postResource(t, s, "release", resourceAction(child), 200), "released")
	requireResourceState(t, postResource(t, s, "state", resourceAction(first), 200), "granted")
	requireResourceState(t, postResource(t, s, "state", resourceAction(second), 200), "pending")
}

// Anchor: Docs/automation-tenants-server.md
func TestRestartPreservesRemovedTaskRunsWithActiveLeases(t *testing.T) {
	s := mockService(t)
	parentID := seedRun(t, s, "orchard")
	parent := resourceAcquire("catalog-parent")
	child := resourceAcquire("catalog-child", resourceRule{"slot", 1})
	childRun := seedResourceChild(t, s, parentID, parent, child, nil)
	childRun.TaskID = s.store.states["orchard"].Runs[parentID].TaskID
	if err := s.store.change("orchard", func(state *tenantState) error {
		state.Runs[childRun.ID] = childRun
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	if _, err := s.report(childRun.ID, ReportRequest{MachineName: child.MachineName, State: "running", LocalRunID: "mock-catalog-local"}); err != nil {
		t.Fatal(err)
	}
	child.LocalRunID = "mock-catalog-local"
	requireResourceState(t, postResource(t, s, "acquire", child, 200), "granted")
	next := resourceAcquire("catalog-waiter", child.Request.Rules...)
	requireResourceState(t, postResource(t, s, "acquire", next, 200), "pending")

	if err := s.store.lock.Close(); err != nil {
		t.Fatal(err)
	}
	for i, tenant := range s.config.Tenants {
		if tenant.ID == "orchard" {
			tenant.Tasks = nil
			s.config.Tenants[i], s.config.tenantByID[tenant.ID] = tenant, tenant
		}
	}
	reopened, err := openStore(s.config)
	if err != nil {
		t.Fatal(err)
	}
	s.store = reopened
	state := reopened.states["orchard"]
	for _, id := range []string{parentID, childRun.ID} {
		_, ignored := state.IgnoredRuns[id]
		if _, exists := state.Runs[id]; !exists || ignored {
			t.Fatalf("active lease failed to protect run %s and its ancestry", id)
		}
	}

	if _, err := s.report(childRun.ID, ReportRequest{MachineName: child.MachineName, State: "failed", LocalRunID: child.LocalRunID}); err != nil {
		t.Fatal(err)
	}
	requireResourceState(t, postResource(t, s, "state", resourceAction(child), 200), "released")
	requireResourceState(t, postResource(t, s, "state", resourceAction(next), 200), "granted")
}

// Anchor: Docs/automation-tenants-server.md
func TestTerminalReportsWithdrawRunResources(t *testing.T) {
	for _, status := range []string{"succeeded", "failed", "cancelled"} {
		t.Run(status, func(t *testing.T) {
			s := mockService(t)
			runID := seedRun(t, s, "orchard")
			held := resourceAcquire("holder", resourceRule{"slot", 1})
			waiting := resourceAcquire("queued-same-run", resourceRule{"slot", 1})
			// From explicit remote association, an ID set before report, and a late local alias.
			switch status {
			case "succeeded":
				held.RemoteRunID = runID
			case "failed":
				held.Request.RunID = runID
			case "cancelled":
				held.LocalRunID = "mock-record"
			}
			waiting.Request.RunID = "mock-record"
			requireResourceState(t, postResource(t, s, "acquire", held, 200), "granted")
			requireResourceState(t, postResource(t, s, "acquire", waiting, 200), "pending")
			next := resourceAcquire("another-run", resourceRule{"slot", 1})
			requireResourceState(t, postResource(t, s, "acquire", next, 200), "pending")
			run, err := s.report(runID, ReportRequest{MachineName: held.MachineName, State: status, LocalRunID: "mock-record"})
			if err != nil || run.State != status {
				t.Fatalf("terminal report = %+v, %v", run, err)
			}
			requireResourceState(t, postResource(t, s, "state", resourceAction(held), 200), "released")
			cancelled := postResource(t, s, "state", resourceAction(waiting), 200)
			requireResourceState(t, cancelled, "cancelled")
			requireResourceError(t, cancelled, "mutex_request_cancelled")
			requireResourceState(t, postResource(t, s, "state", resourceAction(next), 200), "granted")
			late := resourceAcquire("late")
			late.LocalRunID = "mock-record"
			requireResourceError(t, postResource(t, s, "acquire", late, 409), "mutex_request_cancelled")
		})
	}
}

// Anchor: Docs/automation-tenants-server.md
func TestRunTreeTerminationReleasesInheritedResources(t *testing.T) {
	for _, mode := range []string{"report", "discard-active-root", "discard-terminal-root"} {
		t.Run(mode, func(t *testing.T) {
			s := mockService(t)
			s.config.assignments["child-box"] = assignment{"orchard", "pool"}
			id := seedRun(t, s, "orchard")
			if err := s.store.change("orchard", func(state *tenantState) error {
				run := state.Runs[id]
				run.CancelRequested = mode == "discard-active-root"
				run.LocalRunID = "mock-offline"
				state.Runs[id] = run
				return nil
			}); err != nil {
				t.Fatal(err)
			}
			rule := resourceRule{"slot", 1}
			parent := resourceAcquire("parent", rule)
			parent.RemoteRunID = id
			child := resourceAcquire("child", rule)
			child.MachineName = "child-box"
			child.Request.ParentContext = postResource(t, s, "acquire", parent, 200).Context
			childRun := seedResourceChild(t, s, id, parent, child, child.Request.ParentContext)
			child.RemoteRunID = childRun.ID
			requireResourceState(t, postResource(t, s, "acquire", child, 200), "granted")
			next := resourceAcquire("next", rule)
			requireResourceState(t, postResource(t, s, "acquire", next, 200), "pending")

			if mode == "discard-active-root" {
				run, err := s.discard("operator", "orchard", id)
				if err != nil || run.State != "cancelled" || s.store.states["orchard"].Runs[childRun.ID].State != "cancelled" {
					t.Fatalf("discard must force-end offline run tree: %+v, %v", run, err)
				}
			} else {
				failed, err := s.report(id, ReportRequest{MachineName: parent.MachineName, State: "failed"})
				if err != nil {
					t.Fatal(err)
				}
				requireResourceState(t, postResource(t, s, "state", resourceAction(parent), 200), "releasing")
				requireResourceState(t, postResource(t, s, "state", resourceAction(child), 200), "granted")
				requireResourceState(t, postResource(t, s, "state", resourceAction(next), 200), "pending")
				if mode == "discard-terminal-root" {
					run, err := s.discard("operator", "orchard", id)
					if err != nil || run.State != failed.State || run.Revision != failed.Revision ||
						s.store.states["orchard"].Runs[childRun.ID].State != "cancelled" {
						t.Fatalf("discard must end the remaining child without changing the terminal root: %+v, %v", run, err)
					}
				} else if _, err := s.report(childRun.ID, ReportRequest{MachineName: child.MachineName, State: "cancelled"}); err != nil {
					t.Fatal(err)
				}
			}
			requireResourceState(t, postResource(t, s, "state", resourceAction(parent), 200), "released")
			requireResourceState(t, postResource(t, s, "state", resourceAction(child), 200), "released")
			requireResourceState(t, postResource(t, s, "state", resourceAction(next), 200), "granted")
		})
	}
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceExpiryKeepsCompletedChildAfterTombstoneCompaction(t *testing.T) {
	s := mockService(t)
	parentID := seedRun(t, s, "orchard")
	parent := resourceAcquire("compacted-parent")
	child := resourceAcquire("compacted-child")
	child.Request.ParentContext = postResource(t, s, "acquire", parent, 200).Context
	childRun := seedResourceChild(t, s, parentID, parent, child, child.Request.ParentContext)
	child.RemoteRunID = childRun.ID
	deadline := time.Now().Add(-time.Minute)
	child.Request.Deadline = &deadline
	if err := s.store.change("orchard", func(state *tenantState) error {
		beforeDeadline := deadline.Add(-time.Second)
		if _, err := state.Resources.admit(state, child, beforeDeadline); err != nil {
			return err
		}
		state.Resources.advance(beforeDeadline)
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	requireResourceState(t, postResource(t, s, "state", resourceAction(child), 200), "granted")
	if _, err := s.report(childRun.ID, ReportRequest{MachineName: child.MachineName, State: "succeeded",
		Output: json.RawMessage(`{"value":"mock"}`)}); err != nil {
		t.Fatal(err)
	}
	expiry := resourceAction(child)
	expiry.RunID = child.Request.RunID
	expiry.Deadline = &deadline
	if err := s.store.change("orchard", func(state *tenantState) error {
		for i := range resourceTombstoneLimit {
			entry := resourceEntry{Request: resourceRequest{RequestID: fmt.Sprintf("newer-%d", i)}}
			state.Resources.finish(state.Resources.add(entry), "released", nil)
		}
		state.Resources.compact()
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	requireResourceState(t, postResource(t, s, "state", expiry, 200), "missing")
	requireResourceState(t, postResource(t, s, "expire", expiry, 200), "released")
	requireResourceState(t, postResource(t, s, "state", expiry, 200), "missing")
	if run := s.store.states["orchard"].Runs[childRun.ID]; run.State != "succeeded" {
		t.Fatalf("resource expiry changed the completed child: %s", run.State)
	}
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceDeadlineAndCancellationCanPrecedeAcquire(t *testing.T) {
	s := mockService(t)
	past := time.Now().UTC().Add(-time.Hour)
	deadline := resourceAcquire("delayed", resourceRule{"slot", 1})
	deadline.Request.Deadline = &past
	expire := resourceAction(deadline)
	expire.RunID, expire.Deadline = deadline.Request.RunID, &past
	requireResourceState(t, postResource(t, s, "expire", expire, 200), "timed_out")
	timedOut := postResource(t, s, "acquire", deadline, 200)
	requireResourceState(t, timedOut, "timed_out")
	requireResourceError(t, timedOut, "mutex_queue_timeout")
	deadline.Request.RequestID = "request-already-expired"
	requireResourceState(t, postResource(t, s, "acquire", deadline, 200), "timed_out")
	cancel := resourceAcquire("overtaken", resourceRule{"slot", 1})
	requireResourceState(t, postResource(t, s, "release", resourceAction(cancel), 200), "cancelled")
	requireResourceError(t, postResource(t, s, "acquire", cancel, 200), "mutex_request_cancelled")
}

// Anchor: Docs/automation-tenants-server.md
func TestExpiredPendingResourceUnblocksLaterWaiterInStateQuery(t *testing.T) {
	s := mockService(t)
	a, b := resourceRule{"a", 1}, resourceRule{"b", 1}
	holder := resourceAcquire("holder", a)
	held := postResource(t, s, "acquire", holder, 200)
	group := resourceAcquire("group", a, b)
	requireResourceState(t, postResource(t, s, "acquire", group, 200), "pending")
	child := resourceAcquire("child")
	child.Request.ParentContext = &resourceContext{held.Context.CoordinatorID, group.Request.RequestID}
	requireResourceError(t, postResource(t, s, "acquire", child, 409), "mutex_parent_pending")
	next := resourceAcquire("next", b)
	requireResourceState(t, postResource(t, s, "acquire", next, 200), "pending")
	// Put the pending request on the far side of its deadline without sleeping.
	if err := s.store.change("orchard", func(state *tenantState) error {
		entry := state.Resources.Entries[group.Request.RequestID]
		past := time.Now().Add(-time.Hour).UTC()
		entry.Request.Deadline = &past
		state.Resources.Entries[group.Request.RequestID] = entry
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	requireResourceState(t, postResource(t, s, "state", resourceAction(next), 200), "granted")
	timedOut := postResource(t, s, "state", resourceAction(group), 200)
	requireResourceState(t, timedOut, "timed_out")
	requireResourceError(t, timedOut, "mutex_queue_timeout")
	requireResourceState(t, postResource(t, s, "state", resourceAction(holder), 200), "granted")
}

// Anchor: Docs/automation-tenants-server.md
func TestResourceTombstoneRetentionBoundsPersistedLedger(t *testing.T) {
	s := mockService(t)
	active := resourceAcquire("active", resourceRule{"held", 1})
	requireResourceState(t, postResource(t, s, "acquire", active, 200), "granted")
	var last resourceMessage
	for i := 0; i <= resourceTombstoneLimit+10; i++ {
		last = resourceAcquire(fmt.Sprintf("done-%d", i), resourceRule{"free", 1})
		if i%2 == 0 {
			requireResourceState(t, postResource(t, s, "acquire", last, 200), "granted")
			requireResourceState(t, postResource(t, s, "release", resourceAction(last), 200), "released")
		} else {
			requireResourceState(t, postResource(t, s, "release", resourceAction(last), 200), "cancelled")
		}
	}
	data, err := os.ReadFile(s.store.stateFile("orchard"))
	if err != nil {
		t.Fatal(err)
	}
	var persisted tenantState
	if err := json.Unmarshal(data, &persisted); err != nil {
		t.Fatal(err)
	}
	if got := len(persisted.Resources.Entries); got != resourceTombstoneLimit+1 {
		t.Fatalf("persisted entries = %d, want bounded tombstones plus active lease", got)
	}
	requireResourceState(t, postResource(t, s, "state", resourceAction(active), 200), "granted")
	requireResourceState(t, postResource(t, s, "state", resourceAction(last), 200), "released")
	requireResourceState(t, postResource(t, s, "state", resourceAction(resourceAcquire("done-0")), 200), "missing")
}

// Anchor: Docs/automation-tenants-server.md
func TestNativeResourcesIgnoreLegacyURLAndEnableNamedAndPoolDelivery(t *testing.T) {
	base := mockService(t).config
	base.Directory = t.TempDir()
	base.Tenants[0].ServerMachine = "orchard-box"
	base.Tenants[0].Pools = append(base.Tenants[0].Pools, poolConfig{
		Pool: Pool{ID: "workers"}, MachineNames: []string{"worker-box"}, PullSubgraphs: true,
	})
	base.Tenants[1].ResourceServerURL = "obsolete endpoint (intentionally invalid)"
	path := filepath.Join(t.TempDir(), "config.json")
	data, err := json.Marshal(base)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, data, 0600); err != nil {
		t.Fatal(err)
	}
	cfg, err := loadConfig(path)
	if err != nil {
		t.Fatal(err)
	}
	store, err := openStore(cfg)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { store.lock.Close() })
	s := &service{config: cfg, store: store}
	fixtureTask := Task{ID: "job", Name: "Mock job", CanRun: true, GraphFingerprint: "root"}
	poll := func(name string, caps ...string) PollReply {
		t.Helper()
		reply, err := s.poll(PollRequest{MachineName: name, Capabilities: caps, Tasks: []Task{fixtureTask}})
		if err != nil || !reply.ResourceCoordinationEnabled {
			t.Fatalf("%s must advertise native resource coordination: %+v, %v", name, reply, err)
		}
		return reply
	}
	poll("meadow-box")
	poll("orchard-box", serverCapability, mutexCapability)
	poll("worker-box", mutexCapability, subgraphCapability)
	parentID := seedRun(t, s, "orchard")
	if err := s.store.change("orchard", func(state *tenantState) error {
		run := state.Runs[parentID]
		run.LocalRunID = "parent"
		state.Runs[parentID] = run
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	create := func(id, target string) RemoteRun {
		t.Helper()
		dispatch, err := json.Marshal(map[string]any{
			"parent_run_id": "parent", "node_id": "mock-node", "invocation_id": id, "child_run_id": id,
			"root_graph_fingerprint": "root", "graph_fingerprint": "child", "mutation_path": []string{"child"},
			"input": map[string]int{"mock": 1}, "target": target,
		})
		if err != nil {
			t.Fatal(err)
		}
		child, err := s.createChild(ChildRequest{MachineName: "orchard-box", TenantID: "orchard", ParentLocalRunID: "parent",
			TargetMachineName: target, TaskID: "job", Subgraph: dispatch})
		if err != nil {
			t.Fatal(err)
		}
		return child
	}
	named := create("named-child", "worker-box")
	pulled := create("pool-child", "pool:workers")
	if rejected := poll("worker-box", subgraphCapability); len(rejected.Requests) != 0 {
		t.Fatalf("worker without mutex capability received %+v", rejected.Requests)
	}
	mail := poll("worker-box", mutexCapability, subgraphCapability)
	got := map[string]bool{}
	for _, request := range mail.Requests {
		got[request.ID] = request.ResourceCoordinationEnabled
	}
	if !got[named.ID] || !got[pulled.ID] || len(got) != 2 {
		t.Fatalf("both deliveries must use native resources: %+v", mail.Requests)
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestPublishedChildHasOwnTaskAndReusesItsPinnedVersion(t *testing.T) {
	s := mockService(t)
	const taskID = "official.mock-worker"
	feed := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		fmt.Fprintf(w, `{"shared":{"id":"Shared","revision":"s","sha256":"%s"},"scripts":[{"id":"MockWorker","taskId":"%s","tenantId":"orchard","title":"Worker","entry":"MockWorker/worker.csx","revision":"v1","sha256":"%s"}]}`, strings.Repeat("b", 64), taskID, strings.Repeat("a", 64))
	}))
	defer feed.Close()
	tenant := s.config.tenantByID["orchard"]
	tenant.ServerMachine = "orchard-box"
	tenant.ScriptSourceURL = feed.URL + "/catalog.json"
	tenant.Tasks = append(tenant.Tasks, TaskDefinition{ID: taskID, Name: "Worker"})
	s.config.tenantByID[tenant.ID] = tenant
	s.config.assignments["child-box"] = assignment{"orchard", "pool"}
	id := seedRun(t, s, "orchard")
	parent := postAgentRunReport(t, s, id, ReportRequest{MachineName: "orchard-box", State: "running", LocalRunID: "parent-local"})
	caps := []string{mutexCapability, subgraphCapability, tenantSourceCapability, serverCapability}
	worker := PollRequest{MachineName: "child-box", Capabilities: caps[:3]}
	for _, p := range []PollRequest{{MachineName: parent.MachineName, Capabilities: caps}, worker} {
		if _, err := s.poll(p); err != nil {
			t.Fatal(err)
		}
	}
	runs := s.store.states[tenant.ID].Runs
	root := runs[id]
	root.PinnedSource = &DeploymentSource{TaskID: root.TaskID, SourceID: "Parent", Revision: "p1", SharedRevision: "other", SharedSha256: strings.Repeat("b", 64)}
	runs[id] = root
	request := func(call string) ChildRequest {
		raw, err := json.Marshal(subgraphHeader{ParentRunID: "root", NodeID: "node", InvocationID: call, ChildRunID: call, RootGraphFingerprint: "worker-root", GraphFingerprint: "leaf", MutationPath: []string{"local"}, Input: json.RawMessage(`{"key":"value"}`), Target: worker.MachineName})
		if err != nil {
			t.Fatal(err)
		}
		return ChildRequest{TenantID: tenant.ID, MachineName: parent.MachineName, ParentLocalRunID: parent.LocalRunID, TargetMachineName: worker.MachineName, TaskID: taskID, ChildSourceID: "MockWorker", Subgraph: raw}
	}
	if _, err := s.createChild(request("one")); err == nil {
		t.Fatal("different Shared was accepted")
	}
	root.PinnedSource.SharedRevision = "s"
	runs[id] = root
	child, err := s.createChild(request("one"))
	if err != nil {
		t.Fatal(err)
	}
	if child.TaskID != taskID || child.ConfigurationID != taskID || child.ParentRunID != id || child.RootRunID != id || child.PinnedSource == nil || child.PinnedSource.Revision != "v1" {
		t.Fatalf("wrong worker binding: %+v", child)
	}
	feed.Close()
	retry, err := s.createChild(request("one"))
	if err != nil || retry.ID != child.ID {
		t.Fatalf("retry lost the child: %+v %v", retry, err)
	}
	next, err := s.createChild(request("two"))
	if err != nil || next.ID == child.ID || next.PinnedSource == nil || *next.PinnedSource != *child.PinnedSource {
		t.Fatalf("later phase lost the pinned worker: %+v %v", next, err)
	}
	reply, err := s.poll(worker)
	if err != nil || len(reply.Requests) == 0 || reply.Requests[0].TaskID != taskID || reply.Requests[0].DeploymentSource == nil || *reply.Requests[0].DeploymentSource != *child.PinnedSource {
		t.Fatalf("worker mailbox: %+v %v", reply, err)
	}
}

// Anchor: Docs/automation-tenants-server.md#pool-subgraph-delivery
func TestPinnedChildAdmission(t *testing.T) {
	for _, stale := range []bool{true, false} {
		s := mockService(t)
		s.config.assignments["child-box"] = assignment{"orchard", "pool"}
		id := seedRun(t, s, "orchard")
		parent := postAgentRunReport(t, s, id, ReportRequest{MachineName: "orchard-box", State: "running", LocalRunID: "local-parent"})
		caps := []string{mutexCapability, subgraphCapability, tenantSourceCapability}
		worker := PollRequest{MachineName: "child-box", Capabilities: caps}
		if stale {
			worker.Tasks = []Task{{ID: parent.TaskID, Name: "Mock job", CanRun: true, GraphFingerprint: "old"}}
		}
		for _, p := range []PollRequest{{MachineName: parent.MachineName, Capabilities: caps}, worker} {
			if _, err := s.poll(p); err != nil {
				t.Fatal(err)
			}
		}
		payload, err := json.Marshal(subgraphHeader{ParentRunID: parent.LocalRunID, NodeID: "node", InvocationID: "inv", ChildRunID: "child", RootGraphFingerprint: "new", GraphFingerprint: "leaf", MutationPath: []string{"leaf"}, Input: json.RawMessage(`{"value":1}`), Target: worker.MachineName})
		if err != nil {
			t.Fatal(err)
		}
		req := ChildRequest{MachineName: parent.MachineName, ParentLocalRunID: parent.LocalRunID, TargetMachineName: worker.MachineName, TaskID: parent.TaskID, Subgraph: payload}
		if _, err := s.createChild(req); err == nil {
			t.Fatal("unpublished job admitted")
		}
		runs := s.store.states["orchard"].Runs
		root := runs[id]
		root.PinnedSource = &DeploymentSource{TaskID: parent.TaskID, SourceID: "fixture", Revision: "one", SharedRevision: "two", Entry: "fixture/task.csx"}
		runs[id] = root
		if _, err := s.createChild(req); err != nil {
			t.Fatal(err)
		}
		d, err := s.poll(worker)
		if err != nil || len(d.Requests) != 1 || d.Requests[0].DeploymentCatalogPath == "" || d.Requests[0].DeploymentSource == nil || *d.Requests[0].DeploymentSource != *root.PinnedSource {
			t.Fatalf("missing pinned delivery: %+v %v", d, err)
		}
	}
}
