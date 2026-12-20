package automation

import (
	"cmp"
	"crypto/rand"
	"encoding/json"
	"fmt"
	"maps"
	"net/http"
	"slices"
	"strings"
	"time"
	"unicode"
)

const resourceTombstoneLimit = 256

type resourceResponse struct {
	Status      int
	ContentType string
	Body        []byte
}

type resourceContext struct {
	CoordinatorID string `json:"coordinator_id"`
	LeaseID       string `json:"lease_id"`
}

type resourceRule struct {
	Key            string `json:"key"`
	MaxConcurrency int    `json:"max_concurrency"`
}

type resourceRequest struct {
	RequestID     string           `json:"request_id"`
	RunID         string           `json:"run_id"`
	Rules         []resourceRule   `json:"rules"`
	ParentContext *resourceContext `json:"parent_context"`
	Deadline      *time.Time       `json:"queue_deadline_utc"`
}

type resourceMessage struct {
	MachineName      string           `json:"machine_name"`
	TenantID         string           `json:"tenant_id"`
	OwnerMachineName string           `json:"owner_machine_name"`
	Request          *resourceRequest `json:"request"`
	RequestID        string           `json:"request_id"`
	RunID            string           `json:"run_id"`
	RemoteRunID      string           `json:"remote_run_id"`
	LocalRunID       string           `json:"local_run_id"`
	TaskID           string           `json:"task_id"`
	Deadline         *time.Time       `json:"queue_deadline_utc"`
	Context          *resourceContext `json:"context"`
	ParentContext    *resourceContext `json:"parent_context"`
}

type resourceWait struct {
	resourceRule
	Used        int  `json:"used"`
	QueuedAhead bool `json:"queued_ahead"`
}

type resourceLeaseView struct {
	resourceRequest
	State string `json:"state"`
}

type resourceReply struct {
	State   string               `json:"state"`
	Context *resourceContext     `json:"context,omitempty"`
	Waiting []resourceWait       `json:"waiting"`
	Error   *CancellationFailure `json:"error,omitempty"`
	Leases  []resourceLeaseView  `json:"leases"`
}

type resourceFault struct {
	status int
	CancellationFailure
}

func (f *resourceFault) Error() string { return f.Message }

func mutexFault(code, message string) error {
	return &resourceFault{http.StatusConflict, CancellationFailure{code, message}}
}

func invalidResourceRequest(message string) error {
	return &resourceFault{http.StatusBadRequest, CancellationFailure{"mutex_request_invalid", message}}
}

var resourceCancelled = CancellationFailure{"mutex_request_cancelled", "资源申请已撤销，不能再次执行。"}
var resourceTimedOut = CancellationFailure{"mutex_queue_timeout", "等待 Pregel 资源超时，未执行图正文。"}

type resourceEntry struct {
	Request     resourceRequest      `json:"request"`
	Owner       string               `json:"owner"`
	RemoteRunID string               `json:"remote_run_id,omitempty"`
	LocalRunID  string               `json:"local_run_id,omitempty"`
	Claims      []resourceRule       `json:"claims,omitempty"`
	Sequence    uint64               `json:"sequence"`
	Finished    uint64               `json:"finished,omitempty"`
	State       string               `json:"state"`
	Error       *CancellationFailure `json:"error,omitempty"`
}

func (e resourceEntry) active() bool     { return e.State == "pending" || e.holdsSlots() }
func (e resourceEntry) holdsSlots() bool { return e.State == "granted" || e.State == "releasing" }

// Scope is configured by the tenant, never by the requester. Wire keys stay unchanged.
type resourceSlot struct{ key, machine string }

func (l *resourceLedger) slot(owner, key string) resourceSlot {
	if !l.globalKeys[key] {
		return resourceSlot{key, foldResourceKey(owner)}
	}
	return resourceSlot{key: key}
}

type resourceLedger struct {
	globalKeys map[string]bool
	ID         string                   `json:"id"`
	Sequence   uint64                   `json:"sequence"`
	Entries    map[string]resourceEntry `json:"entries"`
}

func (l resourceLedger) clone() resourceLedger {
	l.Entries = maps.Clone(l.Entries)
	return l
}

func (l *resourceLedger) add(entry resourceEntry) resourceEntry {
	if l.Entries == nil {
		l.ID = rand.Text()
		l.Entries = map[string]resourceEntry{}
	}
	l.Sequence++
	entry.Sequence = l.Sequence
	l.Entries[entry.Request.RequestID] = entry
	return entry
}

func (l *resourceLedger) finish(entry resourceEntry, state string, failure *CancellationFailure) {
	l.Sequence++
	entry.State, entry.Error, entry.Finished = state, failure, l.Sequence
	l.Entries[entry.Request.RequestID] = entry
}

func (l *resourceLedger) release(entry resourceEntry) {
	switch entry.State {
	case "pending":
		l.finish(entry, "cancelled", &resourceCancelled)
	case "granted":
		entry.State = "releasing"
		l.Entries[entry.Request.RequestID] = entry
	}
}

// A granted lease or any evidence of execution takes precedence over the queue deadline.
func (state *tenantState) expiredChildQueue(run RemoteRun, now time.Time) *subgraphHeader {
	if len(run.Subgraph) == 0 || childStarted(run) || childQueueTimedOut(run) {
		return nil
	}
	var header subgraphHeader
	if json.Unmarshal(run.Subgraph, &header) != nil || header.ResourceAdmission == nil ||
		!expired(header.ResourceAdmission.QueueDeadlineUTC, now) {
		return nil
	}
	if state.Resources != nil {
		entry := state.Resources.Entries[header.ResourceAdmission.RequestID]
		if entry.holdsSlots() || entry.State == "released" {
			return nil
		}
	}
	return &header
}

func childStarted(run RemoteRun) bool {
	return terminal(run.State) || run.LocalRunID != "" || run.State == "running" || run.State == "awaiting_review"
}

func childQueueTimedOut(run RemoteRun) bool {
	return run.CancelRequested && run.CancellationFailure != nil && run.CancellationFailure.Code == resourceTimedOut.Code
}

func (entry resourceEntry) belongsToChild(run RemoteRun) bool {
	return entry.Request.RunID == run.ChildRunID && strings.EqualFold(entry.Owner, run.MachineName) &&
		(entry.RemoteRunID == "" || entry.RemoteRunID == run.ID)
}

// This only runs on the transaction copy. Keep the timeout and its acquisition barrier together.
func (state *tenantState) expireChildQueue(run RemoteRun, header *subgraphHeader, now time.Time) RemoteRun {
	admission := header.ResourceAdmission
	if admission.RequestID != "" {
		if state.Resources == nil {
			state.Resources = &resourceLedger{}
		}
		ledger := state.Resources
		entry, exists := ledger.Entries[admission.RequestID]
		if !exists {
			entry = ledger.add(resourceEntry{Request: resourceRequest{RequestID: admission.RequestID,
				RunID: run.ChildRunID, ParentContext: header.ParentResourceContext, Deadline: admission.QueueDeadlineUTC},
				Owner: run.MachineName, RemoteRunID: run.ID})
		}
		if entry.belongsToChild(run) && entry.State != "timed_out" {
			ledger.finish(entry, "timed_out", &resourceTimedOut)
			ledger.compact()
		}
	}
	run.CancelRequested = true
	run.CancellationFailure = &resourceTimedOut
	run.Detail = resourceTimedOut.Code + ": " + resourceTimedOut.Message
	run.Revision++
	run.UpdatedAt = now
	if run.AcceptedAt == nil {
		run.State = "failed"
		run.LogsComplete = true
	}
	state.Runs[run.ID] = run
	return run
}

func (l *resourceLedger) ordered(match func(resourceEntry) bool) []resourceEntry {
	var entries []resourceEntry
	for _, entry := range l.Entries {
		if match(entry) {
			entries = append(entries, entry)
		}
	}
	slices.SortFunc(entries, func(a, b resourceEntry) int {
		return cmp.Compare(a.Sequence, b.Sequence)
	})
	return entries
}

func (l *resourceLedger) compact() {
	var ended []resourceEntry
	for _, entry := range l.Entries {
		if !entry.active() {
			ended = append(ended, entry)
		}
	}
	if len(ended) <= resourceTombstoneLimit {
		return
	}
	slices.SortFunc(ended, func(a, b resourceEntry) int {
		return cmp.Compare(a.Finished, b.Finished)
	})
	for _, entry := range ended[:len(ended)-resourceTombstoneLimit] {
		delete(l.Entries, entry.Request.RequestID)
	}
}

// Complete withdrawals before dispatch, so no published grant overlaps a released owner.
func (l *resourceLedger) advance(now time.Time) bool {
	changed := false
	for _, entry := range l.Entries {
		if entry.State == "pending" && expired(entry.Request.Deadline, now) {
			l.finish(entry, "timed_out", &resourceTimedOut)
			changed = true
		}
	}
	children := make(map[string]int)
	for _, entry := range l.Entries {
		if parent := entry.Request.ParentContext; parent != nil && entry.active() {
			children[parent.LeaseID]++
		}
	}
	for id := range l.Entries {
		for entry := l.Entries[id]; entry.State == "releasing" && children[entry.Request.RequestID] == 0; {
			l.finish(entry, "released", nil)
			changed = true
			parent := entry.Request.ParentContext
			if parent == nil {
				break
			}
			children[parent.LeaseID]--
			entry = l.Entries[parent.LeaseID]
		}
	}
	used := l.usedSlots()
	ahead := make(map[resourceSlot]bool)
	for _, entry := range l.ordered(func(e resourceEntry) bool { return e.State == "pending" }) {
		if slices.ContainsFunc(entry.Claims, func(rule resourceRule) bool {
			return ahead[l.slot(entry.Owner, rule.Key)] || used[l.slot(entry.Owner, rule.Key)] >= rule.MaxConcurrency
		}) {
			for _, rule := range entry.Claims {
				ahead[l.slot(entry.Owner, rule.Key)] = true
			}
			continue
		}
		entry.State = "granted"
		l.Entries[entry.Request.RequestID] = entry
		changed = true
		for _, rule := range entry.Claims {
			used[l.slot(entry.Owner, rule.Key)]++
		}
	}
	return changed
}

func (l *resourceLedger) usedSlots() map[resourceSlot]int {
	used := make(map[resourceSlot]int)
	for _, entry := range l.Entries {
		if entry.holdsSlots() {
			for _, rule := range entry.Claims {
				used[l.slot(entry.Owner, rule.Key)]++
			}
		}
	}
	return used
}

func expired(deadline *time.Time, now time.Time) bool {
	return deadline != nil && !now.Before(*deadline)
}

func validResourceText(value string, size int) bool {
	return strings.TrimSpace(value) != "" && clean(value, size)
}

func normalizeResourceRules(rules []resourceRule) ([]resourceRule, error) {
	if rules == nil || len(rules) > 4096 {
		return nil, invalidResourceRequest("缺少资源规则或资源规则过多。")
	}
	limits := make(map[string]int)
	for _, rule := range rules {
		if !validResourceText(rule.Key, 4096) {
			return nil, invalidResourceRequest("资源键无效。")
		}
		if rule.MaxConcurrency < 1 {
			return nil, mutexFault("mutex_limit_invalid", "资源容量必须至少为 1。")
		}
		key := foldResourceKey(rule.Key)
		if limit, exists := limits[key]; exists && limit != rule.MaxConcurrency {
			return nil, resourceLimitConflict(key, limit, rule.MaxConcurrency)
		}
		limits[key] = rule.MaxConcurrency
	}
	normalized := make([]resourceRule, 0, len(limits))
	for key, limit := range limits {
		normalized = append(normalized, resourceRule{key, limit})
	}
	slices.SortFunc(normalized, func(a, b resourceRule) int { return strings.Compare(a.Key, b.Key) })
	return normalized, nil
}

func resourceLimitConflict(key string, active, requested int) error {
	return mutexFault("mutex_limit_conflict", fmt.Sprintf("资源 %q 的容量冲突：%d 与 %d。", key, active, requested))
}

func sameResourceContext(a, b *resourceContext) bool {
	return a == nil && b == nil || a != nil && b != nil && *a == *b
}

func sameResourceDeadline(a, b *time.Time) bool {
	return a == nil && b == nil || a != nil && b != nil && a.Equal(*b)
}

func (l *resourceLedger) parentIdentity(context *resourceContext) (resourceEntry, bool) {
	if context == nil || context.CoordinatorID != l.ID {
		return resourceEntry{}, false
	}
	entry, found := l.Entries[context.LeaseID]
	return entry, found
}

func (l *resourceLedger) authorize(entry resourceEntry, message resourceMessage, allowParent bool) error {
	if strings.EqualFold(entry.Owner, message.MachineName) {
		return nil
	}
	if allowParent && sameResourceContext(message.ParentContext, entry.Request.ParentContext) {
		if parent, found := l.parentIdentity(message.ParentContext); found && strings.EqualFold(parent.Owner, message.MachineName) {
			return nil
		}
	}
	return mutexFault("mutex_owner_mismatch", "资源申请不属于请求机器或其直接子图。")
}

func (l *resourceLedger) admit(state *tenantState, message resourceMessage, now time.Time) (bool, error) {
	request := *message.Request
	rules, err := normalizeResourceRules(request.Rules)
	if err != nil {
		return false, err
	}
	request.Rules = rules
	if entry, exists := l.Entries[request.RequestID]; exists {
		if err := l.authorize(entry, message, false); err != nil {
			return false, err
		}
		original := entry.Request
		if original.RunID != "" && original.RunID != request.RunID ||
			entry.RemoteRunID != "" && message.RemoteRunID != "" && entry.RemoteRunID != message.RemoteRunID ||
			entry.LocalRunID != "" && message.LocalRunID != "" && entry.LocalRunID != message.LocalRunID ||
			(original.Rules != nil || original.Deadline != nil) && !sameResourceDeadline(original.Deadline, request.Deadline) ||
			original.Rules != nil && (!sameResourceContext(original.ParentContext, request.ParentContext) ||
				!slices.Equal(original.Rules, rules)) {
			return false, mutexFault("mutex_request_changed", "资源申请的运行身份、资源键、父租约或排队期限已变化。")
		}
		return false, nil
	}
	entry := resourceEntry{Request: request, Owner: message.MachineName, State: "pending",
		RemoteRunID: message.RemoteRunID, LocalRunID: message.LocalRunID}
	if message.RemoteRunID != "" {
		run, found := state.Runs[message.RemoteRunID]
		if !found || !strings.EqualFold(run.MachineName, entry.Owner) {
			return false, mutexFault("mutex_owner_mismatch", "资源申请的远程运行不属于请求机器。")
		}
		if run.LocalRunID != "" && message.LocalRunID != "" && run.LocalRunID != message.LocalRunID {
			return false, mutexFault("mutex_request_changed", "本地运行身份与已登记运行不一致。")
		}
		if childQueueTimedOut(run) {
			return false, mutexFault(resourceTimedOut.Code, resourceTimedOut.Message)
		}
	}
	if state.resourceRunEnded(entry) {
		return false, mutexFault("mutex_request_cancelled", "运行已结束，资源申请已撤销。")
	}
	if expired(request.Deadline, now) {
		l.finish(l.add(entry), "timed_out", &resourceTimedOut)
		return true, nil
	}
	if request.ParentContext != nil {
		parent, found := l.parentIdentity(request.ParentContext)
		if found && parent.State == "pending" {
			return false, mutexFault("mutex_parent_pending", "父资源租约尚未取得。")
		}
		if !found || parent.State != "granted" {
			return false, mutexFault("mutex_parent_missing", "父资源租约不存在或已关闭。")
		}
		if !strings.EqualFold(parent.Owner, entry.Owner) && !delegatedResourceParent(state, entry, parent, *request.ParentContext) {
			return false, mutexFault("mutex_delegation_missing", "跨机器继承缺少已登记父子图调用的授权。")
		}
	}
	limits := make(map[resourceSlot]int)
	for _, active := range l.Entries {
		if active.active() {
			for _, rule := range active.Claims {
				limits[l.slot(active.Owner, rule.Key)] = rule.MaxConcurrency
			}
		}
	}
	for _, rule := range rules {
		if limit, exists := limits[l.slot(entry.Owner, rule.Key)]; exists && limit != rule.MaxConcurrency {
			return false, resourceLimitConflict(rule.Key, limit, rule.MaxConcurrency)
		}
	}
	entry.Claims = l.claimsFor(entry)
	l.add(entry)
	return true, nil
}

// Derive inheritance from the original requests, including after a scope change on restart.
func (l *resourceLedger) claimsFor(entry resourceEntry) []resourceRule {
	if entry.Request.ParentContext == nil {
		return entry.Request.Rules
	}
	inherited := make(map[resourceSlot]bool)
	for parent, ok := l.parentIdentity(entry.Request.ParentContext); ok; parent, ok = l.parentIdentity(parent.Request.ParentContext) {
		for _, rule := range parent.Request.Rules {
			inherited[l.slot(parent.Owner, rule.Key)] = true
		}
	}
	var claims []resourceRule
	for _, rule := range entry.Request.Rules {
		if !inherited[l.slot(entry.Owner, rule.Key)] {
			claims = append(claims, rule)
		}
	}
	return claims
}

// Cross-machine inheritance requires the exact context from a child delivery already accepted by its owner.
func delegatedResourceParent(state *tenantState, entry, parent resourceEntry, inherited resourceContext) bool {
	for _, run := range state.Runs {
		if run.AcceptedAt == nil || run.ParentRunID == "" || run.ChildRunID != entry.Request.RunID ||
			!strings.EqualFold(run.MachineName, entry.Owner) || entry.RemoteRunID != "" && entry.RemoteRunID != run.ID {
			continue
		}
		parentRun, found := state.Runs[run.ParentRunID]
		if !found || !strings.EqualFold(parentRun.MachineName, parent.Owner) {
			continue
		}
		var invocation struct {
			ParentRunID string           `json:"parent_run_id"`
			Context     *resourceContext `json:"parent_resource_context"`
		}
		if json.Unmarshal(run.Subgraph, &invocation) == nil && invocation.ParentRunID == parent.Request.RunID &&
			sameResourceContext(invocation.Context, &inherited) {
			return true
		}
	}
	return false
}

func (l *resourceLedger) apply(state *tenantState, action string, message resourceMessage, now time.Time) (bool, error) {
	if action == "acquire" {
		return l.admit(state, message, now)
	}
	entry, exists := l.Entries[message.RequestID]
	if exists {
		if err := l.authorize(entry, message, action == "state" || action == "expire"); err != nil {
			return false, err
		}
	}
	switch action {
	case "expire":
		if exists {
			if entry.Request.RunID != message.RunID || !sameResourceDeadline(entry.Request.Deadline, message.Deadline) {
				return false, mutexFault("mutex_request_changed", "排队期限或运行身份与原申请不一致。")
			}
			return false, nil // advance checks all pending deadlines before dispatch.
		}
		if !expired(message.Deadline, now) {
			return false, nil
		}
		owner := message.OwnerMachineName
		if owner == "" {
			owner = message.MachineName
		}
		if !strings.EqualFold(owner, message.MachineName) {
			parent, found := l.parentIdentity(message.ParentContext)
			if !found {
				return false, mutexFault("mutex_parent_missing", "父图必须携带原资源租约。")
			}
			if !strings.EqualFold(parent.Owner, message.MachineName) {
				return false, mutexFault("mutex_owner_mismatch", "父资源租约不属于请求机器。")
			}
		}
		entry = resourceEntry{Request: resourceRequest{RequestID: message.RequestID, RunID: message.RunID,
			ParentContext: message.ParentContext, Deadline: message.Deadline}, Owner: owner}
		l.finish(l.add(entry), "timed_out", &resourceTimedOut)
		return true, nil
	case "release":
		if !exists {
			// An unconfirmed cancellation can reach the server before its original acquire.
			entry = resourceEntry{Request: resourceRequest{RequestID: message.RequestID, RunID: message.RunID,
				ParentContext: message.ParentContext}, Owner: message.MachineName, RemoteRunID: message.RemoteRunID, LocalRunID: message.LocalRunID}
			l.finish(l.add(entry), "cancelled", &resourceCancelled)
			return true, nil
		}
		if message.Context != nil && *message.Context != (resourceContext{l.ID, entry.Request.RequestID}) {
			return false, mutexFault("mutex_context_mismatch", "资源租约身份不匹配。")
		}
		if message.RunID != "" && entry.Request.RunID != "" && message.RunID != entry.Request.RunID {
			return false, mutexFault("mutex_request_changed", "资源申请的运行身份已变化。")
		}
		l.release(entry)
		return entry.State == "pending" || entry.State == "granted", nil
	}
	return false, nil
}

func newResourceReply(state string) resourceReply {
	return resourceReply{State: state, Waiting: []resourceWait{}, Leases: []resourceLeaseView{}}
}

func (l *resourceLedger) reply(action string, message resourceMessage) resourceReply {
	if action == "list" {
		reply := newResourceReply("listed")
		for _, entry := range l.ordered(resourceEntry.active) {
			if strings.EqualFold(entry.Owner, message.MachineName) {
				view := entry.Request
				reply.Leases = append(reply.Leases, resourceLeaseView{view, entry.State})
			}
		}
		return reply
	}
	id := message.RequestID
	if action == "acquire" {
		id = message.Request.RequestID
	}
	entry, exists := l.Entries[id]
	if !exists {
		return newResourceReply("missing")
	}
	reply := newResourceReply(entry.State)
	reply.Error = entry.Error
	if entry.holdsSlots() {
		reply.Context = &resourceContext{l.ID, id}
	}
	if entry.State == "pending" {
		used := l.usedSlots()
		ahead := make(map[resourceSlot]bool)
		for _, older := range l.Entries {
			if older.State == "pending" && older.Sequence < entry.Sequence {
				for _, rule := range older.Claims {
					ahead[l.slot(older.Owner, rule.Key)] = true
				}
			}
		}
		for _, rule := range entry.Claims {
			if used[l.slot(entry.Owner, rule.Key)] >= rule.MaxConcurrency || ahead[l.slot(entry.Owner, rule.Key)] {
				reply.Waiting = append(reply.Waiting, resourceWait{rule, used[l.slot(entry.Owner, rule.Key)], ahead[l.slot(entry.Owner, rule.Key)]})
			}
		}
	}
	return reply
}

func foldResourceKey(key string) string {
	// SimpleFold covers the same Unicode equivalence classes as strings.EqualFold.
	return strings.Map(func(r rune) rune {
		canonical := r
		for next := unicode.SimpleFold(r); next != r; next = unicode.SimpleFold(next) {
			if next < canonical {
				canonical = next
			}
		}
		if lower := unicode.ToLower(canonical); strings.EqualFold(string(canonical), string(lower)) {
			return lower
		}
		return canonical
	}, key)
}

type resourceRunKeys struct {
	remote map[string]bool
	local  map[string]map[string]bool
}

func (keys *resourceRunKeys) add(run RemoteRun) {
	keys.remote[run.ID] = true
	owner := foldResourceKey(run.MachineName)
	if keys.local[owner] == nil {
		keys.local[owner] = make(map[string]bool)
	}
	for _, id := range []string{run.ID, run.LocalRunID, run.ChildRunID} {
		if id != "" {
			keys.local[owner][id] = true
		}
	}
}

func (keys *resourceRunKeys) contains(entry resourceEntry) bool {
	ids := keys.local[foldResourceKey(entry.Owner)]
	return keys.remote[entry.RemoteRunID] || ids[entry.Request.RunID] || ids[entry.LocalRunID]
}

func (state *tenantState) resourceRunEnded(entry resourceEntry) bool {
	for _, run := range state.Runs {
		if !terminal(run.State) || !strings.EqualFold(run.MachineName, entry.Owner) {
			continue
		}
		if entry.RemoteRunID == run.ID || resourceRunMatches(run, entry.Request.RunID) ||
			resourceRunMatches(run, entry.LocalRunID) {
			return true
		}
	}
	return false
}

func resourceRunMatches(run RemoteRun, id string) bool {
	return id != "" && (id == run.ID || id == run.LocalRunID || id == run.ChildRunID)
}

// The run transition and all affected leases are published in the same tenant transaction.
func (state *tenantState) reapEndedResources(previous map[string]RemoteRun, now time.Time) {
	if state.Resources == nil {
		return
	}
	keys := resourceRunKeys{remote: make(map[string]bool), local: make(map[string]map[string]bool)}
	for id, run := range state.Runs {
		old := previous[id]
		if terminal(run.State) && (!terminal(old.State) || old.LocalRunID != run.LocalRunID) {
			keys.add(run)
		}
	}
	if len(keys.remote) == 0 {
		return
	}
	for _, entry := range state.Resources.ordered(resourceEntry.active) {
		if keys.contains(entry) {
			state.Resources.release(entry)
		}
	}
	state.Resources.advance(now)
	state.Resources.compact()
}

func (s *service) resources(w http.ResponseWriter, r *http.Request, action string) (resourceReply, error) {
	switch action {
	case "acquire", "state", "release", "expire", "list":
	default:
		return resourceReply{}, fault(404, "资源协议接口不存在。")
	}
	var raw json.RawMessage
	if err := readJSON(w, r, &raw); err != nil {
		return resourceReply{}, err
	}
	var fields map[string]json.RawMessage
	if json.Unmarshal(raw, &fields) != nil || fields == nil {
		return resourceReply{}, invalidResourceRequest("资源请求必须是 JSON 对象。")
	}
	for key := range fields {
		for _, identity := range []string{"machine_name", "owner_machine_name", "tenant_id", "remote_run_id", "local_run_id", "task_id"} {
			if key != identity && strings.EqualFold(key, identity) {
				return resourceReply{}, invalidResourceRequest("资源协议身份字段必须使用 snake_case。")
			}
		}
	}
	var message resourceMessage
	if json.Unmarshal(raw, &message) != nil {
		return resourceReply{}, invalidResourceRequest("资源请求格式无效。")
	}
	var err error
	message.MachineName, err = machineName(message.MachineName)
	if err != nil {
		return resourceReply{}, err
	}
	if strings.TrimSpace(message.OwnerMachineName) != "" {
		message.OwnerMachineName, err = machineName(message.OwnerMachineName)
		if err != nil {
			return resourceReply{}, err
		}
	} else {
		message.OwnerMachineName = ""
	}
	if !clean(message.RemoteRunID, 256) || !clean(message.LocalRunID, 256) || !clean(message.RunID, 256) || !clean(message.TaskID, 256) {
		return resourceReply{}, invalidResourceRequest("资源申请的运行身份无效。")
	}
	switch action {
	case "acquire":
		if message.Request == nil || !validResourceText(message.Request.RequestID, 256) || !validResourceText(message.Request.RunID, 256) {
			return resourceReply{}, invalidResourceRequest("资源申请或运行身份无效。")
		}
	case "state", "release", "expire":
		if !validResourceText(message.RequestID, 256) ||
			action == "expire" && (message.Deadline == nil || !validResourceText(message.RunID, 256)) {
			return resourceReply{}, invalidResourceRequest("资源申请身份或排队期限无效。")
		}
	}

	s.store.mu.Lock()
	defer s.store.mu.Unlock()
	assigned, err := s.resourceAssignment(message)
	if err != nil {
		return resourceReply{}, err
	}
	if message.OwnerMachineName != "" {
		if _, err := s.assignMachine(message.OwnerMachineName, assigned.TenantID); err != nil {
			return resourceReply{}, fault(403, "资源请求的执行机器必须与调用方属于同一租户。")
		}
	}

	state := s.store.states[assigned.TenantID]
	var ledger resourceLedger
	if state.Resources != nil {
		ledger = state.Resources.clone()
	}
	if _, exists := ledger.Entries[message.RequestID]; action == "expire" && !exists {
		for _, run := range state.Runs {
			if run.ChildRunID != message.RunID {
				continue
			}
			if childQueueTimedOut(run) {
				reply := newResourceReply("timed_out")
				reply.Error = &resourceTimedOut
				return reply, nil
			}
			if childStarted(run) {
				// The durable child outlives a compacted lease tombstone.
				return newResourceReply("released"), nil
			}
		}
	}
	now := time.Now().UTC()
	changed := ledger.advance(now)
	mutated, applyErr := ledger.apply(state, action, message, now)
	if mutated {
		ledger.advance(now)
	}
	if changed || mutated {
		ledger.compact()
		if err := s.store.change(assigned.TenantID, func(next *tenantState) error {
			next.Resources = &ledger
			return nil
		}); err != nil {
			return resourceReply{}, err
		}
	}
	if applyErr != nil {
		return resourceReply{}, applyErr
	}
	return ledger.reply(action, message), nil
}

// Remote runs belong to their dispatch tenant. Unbound local operations use
// the machine's primary membership, just like local run observation.
func (s *service) resourceAssignment(message resourceMessage) (assignment, error) {
	if message.RemoteRunID != "" {
		assigned, err := s.agentRun(message.MachineName, message.RemoteRunID)
		if err != nil {
			return assignment{}, err
		}
		if message.TenantID != "" && message.TenantID != assigned.TenantID {
			return assignment{}, fault(403, "资源请求的租户与远程运行所属租户不一致。")
		}
		return assigned, nil
	}
	if message.TenantID != "" {
		return s.assignMachine(message.MachineName, message.TenantID)
	}
	assignments := s.machineAssignments(message.MachineName)
	if len(assignments) == 1 {
		return assignments[0], nil
	}
	if len(assignments) == 0 {
		return assignment{}, fault(403, "机器不属于目标租户与机器池。")
	}
	context := message.Context
	localID := message.RunID
	if message.Request != nil {
		context = message.Request.ParentContext
		localID = message.Request.RunID
	} else if context == nil {
		context = message.ParentContext
	}
	var selected assignment
	for _, candidate := range assignments {
		state := s.store.states[candidate.TenantID]
		match := context != nil && state.Resources != nil && context.CoordinatorID == state.Resources.ID
		if !match && (message.LocalRunID != "" || localID != "") {
			for _, run := range state.Runs {
				if strings.EqualFold(run.MachineName, message.MachineName) &&
					(resourceRunMatches(run, message.LocalRunID) || resourceRunMatches(run, localID)) {
					match = true
					break
				}
			}
		}
		if match {
			if selected.TenantID != "" {
				return assignment{}, fault(409, "机器属于多个租户，资源请求需要 tenant_id。")
			}
			selected = candidate
		}
	}
	if selected.TenantID == "" {
		return s.assignLocalRun(message.MachineName, "", message.LocalRunID, message.TaskID)
	}
	return selected, nil
}
