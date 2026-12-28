package automation

import (
	"bytes"
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"
)

const mockWatchHookSecret = "mock-watch-hook-secret-for-tests-only"

func mockWatchHook(name, url string) watchHookConfig {
	return watchHookConfig{eventHookConfig: eventHookConfig{Name: name, URL: url, Secret: mockWatchHookSecret}}
}

func reopenWatchStore(t *testing.T, s *service) {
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

func configureMockWatchHooks(t *testing.T, s *service, hooks ...watchHookConfig) {
	t.Helper()
	s.config.Tenants[0].WatchHooks = hooks
	filename := filepath.Join(t.TempDir(), "config.json")
	data, err := json.Marshal(s.config)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filename, data, 0600); err != nil {
		t.Fatal(err)
	}
	config, err := loadConfig(filename)
	if err != nil {
		t.Fatal(err)
	}
	s.config = config
	reopenWatchStore(t, s)
}

func createDeliveryWatch(t *testing.T, s *service, scope string, route WatchRoute) Watch {
	t.Helper()
	watch, err := s.createWatch(Watch{
		TenantID: "orchard", OwnerID: "mock-owner", SensorType: "sample", Scope: scope,
		TargetSpec: map[string]any{"sample": "target"}, TriggerKind: "state_transition",
		TTLExpiresAt: time.Now().UTC().Add(time.Hour), Route: route,
	})
	if err != nil {
		t.Fatal(err)
	}
	return watch
}

func createMockWatchReport(t *testing.T, s *service, watch Watch, eventID string) WatchReport {
	t.Helper()
	postWatchEvent(t, s, watch.TenantID, WatchEvent{
		EventID: eventID, WatchID: watch.ID, EventKind: "state_changed", OccurredAt: time.Now().UTC(),
		Facts:        map[string]any{"sample": "<观察结果>"},
		EvidenceRefs: []WatchEvidenceRef{{Kind: "artifact", Ref: "mock-artifact"}},
	}, http.StatusOK)
	for _, report := range readResourceState(t, s, watch.TenantID).WatchReports {
		if report.EventID == eventID {
			return report
		}
	}
	t.Fatalf("report for %q did not reach disk", eventID)
	return WatchReport{}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchWakeupRecoversAndSendsSignedReport(t *testing.T) {
	type request struct {
		method string
		header http.Header
		body   []byte
	}
	received := make(chan request, 2)
	receiver := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, err := io.ReadAll(r.Body)
		if err != nil {
			t.Error(err)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		received <- request{r.Method, r.Header, body}
		w.WriteHeader(http.StatusNoContent)
	}))
	t.Cleanup(receiver.Close)
	s := mockService(t)
	hook := mockWatchHook("observer", receiver.URL)
	hook.ChannelType, hook.BotRole = "mock-channel", "observer"
	unmatched := mockWatchHook("other", receiver.URL)
	unmatched.BotRole = "other"
	configureMockWatchHooks(t, s, hook, unmatched)
	watch := createDeliveryWatch(t, s, "team_group", WatchRoute{
		ChannelType: hook.ChannelType, BotRole: hook.BotRole, TargetChatRef: "mock-chat",
		FallbackWebhook: receiver.URL + "/fallback?sample=mock-private",
	})
	report := createMockWatchReport(t, s, watch, "mock-event")

	const tenant = "orchard"
	saved := readResourceState(t, s, tenant)
	if saved.SchemaVersion != 1 || len(saved.WatchOutbox) != 1 || saved.WatchOutbox[0].ReportID != report.ID ||
		saved.WatchOutbox[0].Hook != hook.Name || saved.WatchOutbox[0].DeliveryID == "" {
		t.Fatalf("report and matching wakeup did not reach the same state snapshot: %+v", saved.WatchOutbox)
	}
	pending := saved.WatchOutbox[0]
	reopenWatchStore(t, s)
	s.deliverWatchTenant(t.Context(), receiver.Client(), tenant, pending.NextAttemptAt)
	var got request
	select {
	case got = <-received:
	default:
		t.Fatal("recovered wakeup was not sent")
	}
	var payload watchWakeup
	if err := json.Unmarshal(got.body, &payload); err != nil {
		t.Fatal(err)
	}
	if got.method != http.MethodPost || payload.DeliveryID != pending.DeliveryID || payload.ReportID != report.ID ||
		payload.WatchID != watch.ID || payload.TenantID != tenant || payload.Kind != report.Kind ||
		payload.Route.TargetChatRef != watch.Route.TargetChatRef || payload.Route.FallbackWebhook != "" ||
		payload.FactsSnapshot["sample"] != report.FactsSnapshot["sample"] ||
		len(payload.EvidenceRefs) != 1 || payload.EvidenceRefs[0] != report.EvidenceRefs[0] {
		t.Fatalf("recovered wakeup payload = %+v", payload)
	}
	prefix := s.config.Protocol.WebhookHeaderPrefix
	stamp := got.header.Get(prefix + "-Timestamp")
	if _, err := strconv.ParseInt(stamp, 10, 64); err != nil {
		t.Fatalf("invalid webhook timestamp %q", stamp)
	}
	mac := hmac.New(sha256.New, []byte(hook.Secret))
	mac.Write([]byte(stamp + "."))
	mac.Write(got.body)
	if got.header.Get(prefix+"-Signature") != "sha256="+hex.EncodeToString(mac.Sum(nil)) ||
		got.header.Get(prefix+"-Event-Id") != payload.DeliveryID {
		t.Fatal("wakeup signature or event ID does not cover the transmitted wakeup")
	}
	settled := readResourceState(t, s, tenant)
	if len(settled.WatchOutbox) != 0 || settled.WatchReports[report.ID].DeliveredAt != nil {
		t.Fatal("Shell acceptance must clear the wakeup while leaving message delivery unacknowledged")
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchAckClearsAllPendingWakeupsIncludingOtherDueHooks(t *testing.T) {
	s := mockService(t)
	configureMockWatchHooks(t, s, mockWatchHook("first", "http://127.0.0.1/first"),
		mockWatchHook("second", "http://127.0.0.1/second"))
	watch := createDeliveryWatch(t, s, "team_group", WatchRoute{})
	report := createMockWatchReport(t, s, watch, "mock-event")
	requestBody := []byte(`{"tenant_id":"orchard","external_message_id":"mock-message"}`)
	ack := func() {
		reply := httptest.NewRecorder()
		s.serve(reply, httptest.NewRequest(http.MethodPost,
			"/internal/watch/reports/"+report.ID+"/ack", bytes.NewReader(requestBody)))
		if reply.Code != http.StatusOK {
			t.Fatalf("internal ack returned %d: %s", reply.Code, reply.Body)
		}
	}
	sends := 0
	client := &http.Client{Transport: transportFunc(func(r *http.Request) (*http.Response, error) {
		defer r.Body.Close()
		sends++
		// The Shell can ack before replying to a wakeup. Other due entries must disappear.
		ack()
		return nil, errors.New("mock lost HTTP response")
	})}
	s.deliverWatchTenant(t.Context(), client, watch.TenantID, time.Now())
	reopenWatchStore(t, s)
	before := readResourceState(t, s, watch.TenantID)
	ack()
	s.deliverWatchTenant(t.Context(), client, watch.TenantID, time.Now().Add(time.Hour))
	after := readResourceState(t, s, watch.TenantID)
	receipt := after.WatchReports[report.ID]
	if sends != 1 || len(before.WatchOutbox) != 0 || len(after.WatchOutbox) != 0 ||
		receipt.ExternalMessageID != "mock-message" || receipt.DeliveredAt == nil || before.WatchReports[report.ID].DeliveredAt == nil ||
		!receipt.DeliveredAt.Equal(*before.WatchReports[report.ID].DeliveredAt) {
		t.Fatalf("ack repeated work or changed the receipt: sends=%d, receipt=%+v, queue=%+v", sends, receipt, after.WatchOutbox)
	}
}

// Anchor: Docs/automation-tenants-server.md#watch-core
func TestWatchWakeupUsesFallbackOnceAfterRepeatedFailure(t *testing.T) {
	s := mockService(t)
	hook := mockWatchHook("mock-shell", "http://127.0.0.1/shell")
	configureMockWatchHooks(t, s, hook)
	watch := createDeliveryWatch(t, s, "team_group", WatchRoute{FallbackWebhook: "http://127.0.0.1/fallback"})
	report := createMockWatchReport(t, s, watch, "mock-event")
	entry := readResourceState(t, s, watch.TenantID).WatchOutbox[0]
	shellAttempts, fallbackAttempts := 0, 0
	client := &http.Client{Transport: transportFunc(func(r *http.Request) (*http.Response, error) {
		defer r.Body.Close()
		switch r.URL.Path {
		case "/shell":
			shellAttempts++
			if got := r.Header.Get(s.config.Protocol.WebhookHeaderPrefix + "-Event-Id"); got != entry.DeliveryID {
				t.Fatalf("retry changed delivery ID to %q", got)
			}
			return nil, errors.New("mock shell unavailable")
		case "/fallback":
			fallbackAttempts++
			var alert map[string]string
			err := json.NewDecoder(r.Body).Decode(&alert)
			if err != nil || r.Method != http.MethodPost || alert["type"] != "watch.delivery_failed" ||
				alert["watch_id"] != watch.ID || alert["report_id"] != report.ID || alert["delivery_id"] != entry.DeliveryID {
				t.Fatalf("fallback alert = %+v, %v", alert, err)
			}
			return &http.Response{StatusCode: http.StatusNoContent, Body: io.NopCloser(strings.NewReader(""))}, nil
		default:
			t.Fatalf("unexpected POST to %s", r.URL.Path)
			return nil, nil
		}
	})}
	for i := 1; i <= watchFallbackThreshold; i++ {
		s.deliverWatchTenant(t.Context(), client, watch.TenantID, entry.NextAttemptAt)
		queue := readResourceState(t, s, watch.TenantID).WatchOutbox
		if len(queue) != 1 || queue[0].Attempts != i || queue[0].NextAttemptAt.Before(time.Now()) ||
			(queue[0].FallbackSent != (i == watchFallbackThreshold)) {
			t.Fatalf("retry %d: %+v", i, queue)
		}
		entry = queue[0]
	}
	reopenWatchStore(t, s)
	s.deliverWatchTenant(t.Context(), client, watch.TenantID, entry.NextAttemptAt)
	if fallbackAttempts != 1 || shellAttempts != watchFallbackThreshold+1 {
		t.Fatalf("fallback should be sent once while the Shell keeps retrying: shell=%d, fallback=%d", shellAttempts, fallbackAttempts)
	}
}
