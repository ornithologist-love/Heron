package automation

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

const mockWatchMCPToken = "mock-watch-mcp-shared-token-for-tests"

func connectWatchMCP(t *testing.T, endpoint, token string) *mcp.ClientSession {
	t.Helper()
	transport := &mcp.StreamableClientTransport{Endpoint: endpoint, DisableStandaloneSSE: true, MaxRetries: -1,
		HTTPClient: &http.Client{Timeout: 5 * time.Second, Transport: transportFunc(func(r *http.Request) (*http.Response, error) {
			request := r.Clone(r.Context())
			request.Header.Set("Authorization", "Bearer "+token)
			return http.DefaultTransport.RoundTrip(request)
		})},
	}
	client := mcp.NewClient(&mcp.Implementation{Name: "mock-watch-client", Version: "1"}, nil)
	session, err := client.Connect(t.Context(), transport, nil)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = session.Close() })
	return session
}

func callWatchTool(t *testing.T, client *mcp.ClientSession, name string, args map[string]any, status int, out any) {
	t.Helper()
	result, err := client.CallTool(t.Context(), &mcp.CallToolParams{Name: name, Arguments: args})
	if err != nil {
		t.Fatalf("%s: %v", name, err)
	}
	data, err := json.Marshal(result.StructuredContent)
	if err != nil {
		t.Fatal(err)
	}
	if status != http.StatusOK {
		var failure struct {
			Status int `json:"status"`
		}
		if err := json.Unmarshal(data, &failure); err != nil || !result.IsError || failure.Status != status {
			t.Fatalf("%s: expected status %d, got %s, isError=%t", name, status, data, result.IsError)
		}
		return
	}
	if result.IsError {
		t.Fatalf("%s: %s", name, data)
	}
	if out != nil {
		if err := json.Unmarshal(data, out); err != nil {
			t.Fatalf("%s: %v, body %s", name, err, data)
		}
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchMCPToolsLifecycleAndMessageLookup(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("mock-shell", "http://127.0.0.1/shell"))
	s.config.MCP = &mcpConfig{TenantIDs: []string{"orchard"}, BearerToken: mockWatchMCPToken}
	server := httptest.NewServer(s.automationMCP())
	t.Cleanup(server.Close)
	client := connectWatchMCP(t, server.URL+"/automation", mockWatchMCPToken)

	var watch Watch
	callWatchTool(t, client, "watch_create", map[string]any{
		"actor_id": "mock-operator", "scope": "personal", "sensor_type": "sample", "trigger_kind": "state_transition",
		"target_spec": map[string]string{"sample": "mock-target"}, "ttl_expires_at": time.Now().UTC().Add(time.Hour),
	}, http.StatusOK, &watch)
	if watch.OwnerID != "mock-operator" || watch.ID == "" || watch.Status != "active" {
		t.Fatalf("created watch = %+v", watch)
	}
	var watches struct{ Items []Watch }
	callWatchTool(t, client, "watch_list", map[string]any{"actor_id": watch.OwnerID}, http.StatusOK, &watches)
	if len(watches.Items) != 1 || watches.Items[0].ID != watch.ID {
		t.Fatalf("listed watches = %+v", watches)
	}
	target := map[string]any{"actor_id": watch.OwnerID, "watch_id": watch.ID}
	for _, action := range []struct{ tool, status string }{
		{"watch_get", "active"}, {"watch_pause", "paused"}, {"watch_resume", "active"},
	} {
		var got Watch
		callWatchTool(t, client, action.tool, target, http.StatusOK, &got)
		if got.ID != watch.ID || got.Status != action.status {
			t.Fatalf("%s returned %+v", action.tool, got)
		}
	}

	report := createMockWatchReport(t, s, watch, "mock-event")
	var reports struct{ Items []WatchReport }
	callWatchTool(t, client, "report_list", target, http.StatusOK, &reports)
	if len(reports.Items) != 1 || reports.Items[0].ID != report.ID {
		t.Fatalf("listed reports = %+v", reports)
	}
	reportTarget := map[string]any{"actor_id": watch.OwnerID, "report_id": report.ID}
	var got watchReportResult
	callWatchTool(t, client, "report_get", reportTarget, http.StatusOK, &got)
	if got.Report.ID != report.ID || got.Watch.ID != watch.ID {
		t.Fatalf("report lookup = %+v", got)
	}
	reportTarget["external_message_id"] = "mock-message"
	var ack WatchReport
	callWatchTool(t, client, "report_ack_delivery", reportTarget, http.StatusOK, &ack)
	if ack.DeliveredAt == nil || ack.ExternalMessageID != reportTarget["external_message_id"] ||
		len(readResourceState(t, s, watch.TenantID).WatchOutbox) != 0 {
		t.Fatalf("MCP receipt did not bind the message and clear the queue: %+v", ack)
	}
	got = watchReportResult{}
	callWatchTool(t, client, "report_resolve_by_message", map[string]any{
		"actor_id": watch.OwnerID, "external_message_id": ack.ExternalMessageID,
	}, http.StatusOK, &got)
	if got.Report.ID != report.ID || got.Report.ExternalMessageID != ack.ExternalMessageID || got.Watch.ID != watch.ID {
		t.Fatalf("message lookup = %+v", got)
	}
	another := createMockWatchReport(t, s, watch, "another-event")
	reportTarget["report_id"] = another.ID
	callWatchTool(t, client, "report_ack_delivery", reportTarget, http.StatusConflict, nil)
	var stopped Watch
	callWatchTool(t, client, "watch_stop", target, http.StatusOK, &stopped)
	if stopped.Status != "stopped" {
		t.Fatalf("stopped watch = %+v", stopped)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchMCPEnforcesScopeAndBindsNamedCaller(t *testing.T) {
	s := mockService(t)
	named := mcpCaller{Name: "mock-observer", BearerToken: "mock-watch-mcp-named-token-for-tests", MaxReruns: 1, MaxStartsPerHour: 1}
	s.config.MCP = &mcpConfig{TenantIDs: []string{"orchard"}, BearerToken: mockWatchMCPToken, Callers: []mcpCaller{named}}
	server := httptest.NewServer(s.automationMCP())
	t.Cleanup(server.Close)
	shared := connectWatchMCP(t, server.URL+"/automation", mockWatchMCPToken)
	observer := connectWatchMCP(t, server.URL+"/automation", named.BearerToken)

	team := createDeliveryWatch(t, s, "team_group", WatchRoute{})
	personal := createDeliveryWatch(t, s, "personal", WatchRoute{})
	teamReport := createMockWatchReport(t, s, team, "team-event")
	privateReport := createMockWatchReport(t, s, personal, "private-event")
	if _, err := s.ackWatchReportDelivery(personal.TenantID, privateReport.ID, "private-message"); err != nil {
		t.Fatal(err)
	}
	const member = "mock-member"
	var listed struct{ Items []WatchReport }
	callWatchTool(t, shared, "report_list", map[string]any{"actor_id": member}, http.StatusOK, &listed)
	if len(listed.Items) != 1 || listed.Items[0].ID != teamReport.ID {
		t.Fatalf("member's report list = %+v", listed)
	}
	callWatchTool(t, shared, "report_get", map[string]any{"actor_id": member, "report_id": teamReport.ID}, http.StatusOK, nil)
	callWatchTool(t, shared, "watch_stop", map[string]any{"actor_id": member, "watch_id": team.ID}, http.StatusForbidden, nil)
	callWatchTool(t, shared, "report_ack_delivery", map[string]any{
		"actor_id": member, "report_id": teamReport.ID, "external_message_id": "other-message",
	}, http.StatusForbidden, nil)

	for _, tool := range []string{"watch_get", "watch_stop"} {
		callWatchTool(t, shared, tool, map[string]any{"actor_id": member, "is_admin": true, "watch_id": personal.ID},
			http.StatusForbidden, nil)
	}
	callWatchTool(t, shared, "report_get", map[string]any{"actor_id": member, "report_id": privateReport.ID}, http.StatusForbidden, nil)
	callWatchTool(t, shared, "report_resolve_by_message", map[string]any{
		"actor_id": member, "external_message_id": "private-message",
	}, http.StatusForbidden, nil)
	callWatchTool(t, observer, "watch_get", map[string]any{
		"actor_id": personal.OwnerID, "is_admin": true, "watch_id": personal.ID,
	}, http.StatusForbidden, nil)
	callWatchTool(t, observer, "watch_stop", map[string]any{
		"actor_id": team.OwnerID, "is_admin": true, "watch_id": team.ID,
	}, http.StatusForbidden, nil)
	var namedWatch Watch
	callWatchTool(t, observer, "watch_create", map[string]any{
		"actor_id": personal.OwnerID, "scope": "personal", "sensor_type": "sample", "trigger_kind": "state_transition",
		"target_spec": map[string]string{"sample": "mock-target"}, "ttl_expires_at": time.Now().UTC().Add(time.Hour),
	}, http.StatusOK, &namedWatch)
	if namedWatch.OwnerID != "mcp:"+named.Name {
		t.Fatalf("named credential created a watch for %q", namedWatch.OwnerID)
	}
	callWatchTool(t, observer, "watch_get", map[string]any{"watch_id": namedWatch.ID}, http.StatusOK, nil)

	var stopped Watch
	callWatchTool(t, shared, "watch_stop", map[string]any{"actor_id": member, "is_admin": true, "watch_id": team.ID}, http.StatusOK, &stopped)
	if stopped.Status != "stopped" {
		t.Fatalf("team admin stop returned %+v", stopped)
	}
	callWatchTool(t, shared, "watch_get", map[string]any{
		"actor_id": member, "tenant_id": "meadow", "watch_id": team.ID,
	}, http.StatusForbidden, nil)
}
