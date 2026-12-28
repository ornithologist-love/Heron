package automation

import (
	"context"
	"slices"
	"strings"
	"time"

	"github.com/modelcontextprotocol/go-sdk/mcp"
)

type watchClaims struct {
	ActorID string `json:"actor_id,omitempty" jsonschema:"User identity supplied by the trusted shared caller. Ignored for named credentials."`
	IsAdmin bool   `json:"is_admin,omitempty" jsonschema:"Tenant administrator claim from the trusted shared caller. Ignored for named credentials."`
}

type watchCaller struct {
	actor string
	admin bool
}

func (s *service) watchCaller(id mcpIdentity, claims watchClaims, tenant string) watchCaller {
	actor := id.Actor
	if actor == mcpActor {
		// The shared credential delegates the real user's identity. A bare anonymous call
		// has no owner identity, even on a loopback MCP endpoint.
		actor = ""
		if s.config.MCP.BearerToken != "" {
			actor = strings.TrimSpace(claims.ActorID)
		}
		return watchCaller{actor: actor, admin: actor != "" && (claims.IsAdmin || s.config.administers(actor, tenant))}
	}
	if id.UserName != "" {
		actor = id.UserName
	}
	return watchCaller{actor: actor, admin: s.config.administers(actor, tenant)}
}

func (c watchCaller) owns(owner string) bool {
	return c.actor != "" && c.actor == owner
}

func (c watchCaller) canRead(scope, owner string) bool {
	return scope == "team_group" || c.owns(owner)
}

func (c watchCaller) canManage(scope, owner string) bool {
	return c.owns(owner) || (scope == "team_group" && c.admin)
}

type mcpWatchTenantInput struct {
	watchClaims
	TenantID string `json:"tenant_id,omitempty" jsonschema:"Tenant ID; required when more than one tenant is enabled."`
}

type mcpWatchCreateInput struct {
	mcpWatchTenantInput
	OwnerID             string             `json:"owner_id,omitempty" jsonschema:"If supplied, must match the authenticated actor."`
	Scope               string             `json:"scope" jsonschema:"team_group or personal."`
	SensorType          string             `json:"sensor_type"`
	TargetSpec          map[string]any     `json:"target_spec"`
	Watermark           string             `json:"watermark,omitempty"`
	TriggerKind         string             `json:"trigger_kind" jsonschema:"terminal_batch, state_transition or threshold."`
	TriggerRule         *WatchTriggerRule  `json:"trigger_rule,omitempty"`
	BatchMaxWaitSeconds int                `json:"batch_max_wait_seconds,omitempty"`
	Route               WatchRoute         `json:"route,omitempty"`
	NotifyPolicy        *WatchNotifyPolicy `json:"notify_policy,omitempty"`
	DailyWakeBudget     int                `json:"daily_wake_budget,omitempty" jsonschema:"Maximum report wakeups per day. Zero is unlimited."`
	TTLExpiresAt        time.Time          `json:"ttl_expires_at" jsonschema:"Expiration timestamp in RFC 3339 format."`
}

type mcpWatchListInput struct {
	mcpPageInput
	watchClaims
}

type mcpWatchTargetInput struct {
	mcpWatchTenantInput
	WatchID string `json:"watch_id"`
}

type mcpReportListInput struct {
	mcpWatchListInput
	WatchID string `json:"watch_id,omitempty" jsonschema:"Optional watch ID. Select its tenant when more than one tenant is enabled."`
}

type mcpReportTargetInput struct {
	mcpWatchTenantInput
	ReportID string `json:"report_id"`
}

type mcpReportAckInput struct {
	mcpReportTargetInput
	ExternalMessageID string `json:"external_message_id"`
}

func (s *service) addWatchTools(server *mcp.Server, id mcpIdentity) {
	s.addWatchMemoryTools(server, id)
	addAutomationTool(server, "watch_create", "Create a persistent Watch owned by the authenticated actor.", false, false, false,
		func(_ context.Context, in mcpWatchCreateInput) (any, error) { return s.mcpCreateWatch(id, in) })
	addAutomationTool(server, "watch_list", "List team Watches and personal Watches owned by this actor.", true, true, false,
		func(_ context.Context, in mcpWatchListInput) (any, error) { return s.mcpListWatches(id, in) })
	addAutomationTool(server, "watch_get", "Read a Watch and its current lifecycle state.", true, true, false,
		func(_ context.Context, in mcpWatchTargetInput) (any, error) {
			watch, err := s.mcpWatchTarget(id, in, false)
			return watchForMCP(watch), err
		})
	for _, action := range []struct {
		name, description string
		destructive       bool
		apply             func(string, string) (Watch, error)
	}{
		{"watch_pause", "Temporarily pause Sensor polling for a Watch.", false, s.pauseWatch},
		{"watch_resume", "Resume a paused Watch within its original TTL.", false, s.resumeWatch},
		{"watch_stop", "Permanently stop a Watch.", true, s.stopWatch},
	} {
		addAutomationTool(server, action.name, action.description, false, true, action.destructive,
			func(_ context.Context, in mcpWatchTargetInput) (any, error) {
				watch, err := s.mcpWatchTarget(id, in, true)
				if err != nil {
					return nil, err
				}
				changed, err := action.apply(watch.TenantID, watch.ID)
				return watchForMCP(changed), err
			})
	}
	addAutomationTool(server, "report_list", "List visible Watch reports, newest first. Optionally limit to one Watch.", true, true, false,
		func(_ context.Context, in mcpReportListInput) (any, error) { return s.mcpListWatchReports(id, in) })
	addAutomationTool(server, "report_get", "Read a Watch report and its associated Watch summary.", true, true, false,
		func(_ context.Context, in mcpReportTargetInput) (any, error) { return s.mcpWatchReport(id, in, false) })
	addAutomationTool(server, "report_resolve_by_message", "Find a report and its Watch by the delivered external message ID.", true, true, false,
		func(_ context.Context, in struct {
			mcpWatchTenantInput
			ExternalMessageID string `json:"external_message_id"`
		}) (any, error) {
			tenant, err := s.mcpTenant(in.TenantID)
			if err != nil {
				return nil, err
			}
			result, err := s.resolveWatchReportByMessage(tenant.ID, in.ExternalMessageID)
			if err != nil {
				return nil, err
			}
			if !s.watchCaller(id, in.watchClaims, tenant.ID).canRead(result.Watch.Scope, result.Watch.OwnerID) {
				return nil, fault(403, "此调用方无权查看观察报告。")
			}
			return result, nil
		})
	addAutomationTool(server, "report_ack_delivery", "Bind a delivered message ID to a Watch report and clear pending wakeups.", false, true, false,
		func(_ context.Context, in mcpReportAckInput) (any, error) {
			result, err := s.mcpWatchReport(id, in.mcpReportTargetInput, true)
			if err != nil {
				return nil, err
			}
			return s.ackWatchReportDelivery(result.Watch.TenantID, result.Report.ID, in.ExternalMessageID)
		})
}

func watchForMCP(watch Watch) Watch {
	watch.Route.FallbackWebhook = ""
	return watch
}

func (s *service) mcpCreateWatch(id mcpIdentity, in mcpWatchCreateInput) (any, error) {
	tenant, err := s.mcpTenant(in.TenantID)
	if err != nil {
		return nil, err
	}
	caller := s.watchCaller(id, in.watchClaims, tenant.ID)
	if caller.actor == "" || !clean(caller.actor, 128) || (in.OwnerID != "" && !caller.owns(in.OwnerID)) {
		return nil, fault(403, "创建观察任务需要有效的调用方身份，且归属人必须为调用方。")
	}
	watch, err := s.createWatch(Watch{TenantID: tenant.ID, OwnerID: caller.actor, Scope: in.Scope,
		SensorType: in.SensorType, TargetSpec: in.TargetSpec, Watermark: in.Watermark, TriggerKind: in.TriggerKind,
		TriggerRule:         in.TriggerRule,
		BatchMaxWaitSeconds: in.BatchMaxWaitSeconds, Route: in.Route, TTLExpiresAt: in.TTLExpiresAt,
		NotifyPolicy: in.NotifyPolicy, DailyWakeBudget: in.DailyWakeBudget})
	return watchForMCP(watch), err
}

func (s *service) mcpListWatches(id mcpIdentity, in mcpWatchListInput) (any, error) {
	tenants, err := s.mcpTenants(in.TenantID)
	if err != nil {
		return nil, err
	}
	items := []Watch{}
	for _, tenant := range tenants {
		watches, err := s.listWatches(tenant.ID)
		if err != nil {
			return nil, err
		}
		caller := s.watchCaller(id, in.watchClaims, tenant.ID)
		for _, watch := range watches {
			if caller.canRead(watch.Scope, watch.OwnerID) {
				items = append(items, watchForMCP(watch))
			}
		}
	}
	return mcpPage(items, in.Offset, in.Limit)
}

func (s *service) mcpWatchTarget(id mcpIdentity, in mcpWatchTargetInput, manage bool) (Watch, error) {
	tenant, err := s.mcpTenant(in.TenantID)
	if err != nil {
		return Watch{}, err
	}
	watch, err := s.getWatch(tenant.ID, in.WatchID)
	if err != nil {
		return Watch{}, err
	}
	caller := s.watchCaller(id, in.watchClaims, tenant.ID)
	if !caller.canRead(watch.Scope, watch.OwnerID) || (manage && !caller.canManage(watch.Scope, watch.OwnerID)) {
		return Watch{}, fault(403, "此调用方无权访问或管理该观察任务。")
	}
	return watch, nil
}

func (s *service) mcpWatchReport(id mcpIdentity, in mcpReportTargetInput, manage bool) (watchReportResult, error) {
	tenant, err := s.mcpTenant(in.TenantID)
	if err != nil {
		return watchReportResult{}, err
	}
	result, err := s.getWatchReport(tenant.ID, in.ReportID)
	if err != nil {
		return watchReportResult{}, err
	}
	caller := s.watchCaller(id, in.watchClaims, tenant.ID)
	if !caller.canRead(result.Watch.Scope, result.Watch.OwnerID) || (manage && !caller.canManage(result.Watch.Scope, result.Watch.OwnerID)) {
		return watchReportResult{}, fault(403, "此调用方无权访问或确认该观察报告。")
	}
	return result, nil
}

func (s *service) mcpListWatchReports(id mcpIdentity, in mcpReportListInput) (any, error) {
	tenants, err := s.mcpTenants(in.TenantID)
	if err != nil {
		return nil, err
	}
	if in.WatchID != "" && len(tenants) != 1 {
		return nil, fault(400, "按观察任务筛选报告时需要 tenant_id。")
	}
	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	now := time.Now().UTC()
	items := []WatchReport{}
	for _, tenant := range tenants {
		state, err := s.watchState(tenant.ID, now)
		if err != nil {
			return nil, err
		}
		caller := s.watchCaller(id, in.watchClaims, tenant.ID)
		if in.WatchID != "" {
			watch, exists := state.Watches[in.WatchID]
			if !exists {
				return nil, fault(404, "观察任务不存在。")
			}
			if !caller.canRead(watch.Scope, watch.OwnerID) {
				return nil, fault(403, "此调用方无权查看观察报告。")
			}
		}
		for _, report := range state.WatchReports {
			watch := state.Watches[report.WatchID]
			if (in.WatchID == "" || in.WatchID == watch.ID) && caller.canRead(watch.Scope, watch.OwnerID) {
				items = append(items, report)
			}
		}
	}
	slices.SortFunc(items, func(a, b WatchReport) int {
		if order := b.CreatedAt.Compare(a.CreatedAt); order != 0 {
			return order
		}
		return strings.Compare(a.ID, b.ID)
	})
	return mcpPage(items, in.Offset, in.Limit)
}
