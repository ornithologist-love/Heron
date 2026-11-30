package automation

import (
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"testing"
)

// Anchor: Docs/automation-tenants-server.md#publication-ledger
func TestInvalidHotPublicationLedgerKeepsLastApprovedCatalog(t *testing.T) {
	s := mockService(t)
	tenant := s.config.tenantByID["orchard"]
	tenant.ApprovedWorkflowsPath = filepath.Join(t.TempDir(), "ledger.json")
	s.config.tenantByID[tenant.ID] = tenant
	for i := range s.config.Tenants {
		if s.config.Tenants[i].ID == tenant.ID {
			s.config.Tenants[i] = tenant
		}
	}
	approved := CatalogTask{TenantID: tenant.ID, ID: "mock-approved", Name: "Mock approved"}
	valid := []byte(`{"schema":1,"published":{"accepted":{"tenant_id":"orchard","task_id":"mock-approved","title":"Mock approved","definition_id":"mock-graph"}}}`)
	// A parseable entry under an unsupported schema must not replace an approved entry.
	invalid := []byte(`{"schema":99,"published":{"replacement":{"tenant_id":"orchard","task_id":"mock-unreviewed","title":"Mock unreviewed"}}}`)
	if len(valid) == len(invalid) {
		t.Fatal("test ledger sizes must differ to trigger a hot read even when modification times match")
	}
	queryCatalog := func() []CatalogTask {
		t.Helper()
		request := httptest.NewRequest(http.MethodGet, "/api/remote-automation?tenant_id="+tenant.ID, nil)
		request.Header.Set(s.config.Protocol.ActorHeader, "operator")
		reply := httptest.NewRecorder()
		s.serve(reply, request)
		var inventory Inventory
		if err := json.Unmarshal(reply.Body.Bytes(), &inventory); reply.Code != http.StatusOK || err != nil {
			t.Fatalf("catalog query: HTTP %d %s (%v)", reply.Code, reply.Body, err)
		}
		return inventory.Tasks
	}
	if err := os.WriteFile(tenant.ApprovedWorkflowsPath, valid, 0600); err != nil {
		t.Fatal(err)
	}
	before := queryCatalog()
	if !slices.Contains(before, approved) {
		t.Fatalf("approved workflow did not enter the catalog: %+v", before)
	}
	if err := os.WriteFile(tenant.ApprovedWorkflowsPath, invalid, 0600); err != nil {
		t.Fatal(err)
	}
	after := queryCatalog()
	if len(after) != len(before) {
		t.Fatalf("invalid ledger changed the approved catalog size: got %+v, want %+v", after, before)
	}
	for _, task := range before {
		if !slices.Contains(after, task) {
			t.Fatalf("invalid ledger displaced approved task %+v from %+v", task, after)
		}
	}
}
