---
type: architecture
covers: [Source/AutomationTenants.Server/**, Pack.Server.ps1]
---

# AutomationTenants server

The Go service owns tenant and machine-pool assignment, dispatch receipts, durable run views, tenant resource pools, schedules, webhook delivery and the automation MCP entrance. The native [Worker](automation-tenants.md) owns execution, review continuation and subgraph definitions and communicates with the service over the existing JSON protocol.

## Tenant boundary

The service listens only on loopback. An embedding HTTP host verifies human identity before forwarding an actor; the service applies the configured tenant and task scope. Machine names keep their existing registration contract. The service introduces no device authentication or credential issuance.

A machine can belong to multiple tenants and has one pool in each of them. The control service delivers the union of its assigned work in one poll. Every run and receipt stays with the tenant that issued it, so membership in multiple tenants does not merge their catalogs or records. Native snapshots remain opaque execution evidence rather than another server-side step state machine. A remote subgraph request retains its registered root and encoded input; the Worker validates executable identity.

The host's administrator can replace a machine's memberships while the server is running. These assignments are durable and take precedence over the bootstrap machine list. The service prevents removing membership that still owns active execution or unfinished delivery. With one tenant, an unlisted machine can use its default pool. With multiple tenants, unlisted machines require an explicit host opt-in (`allow_default_tenant_fallback`) to use the configured default tenant and its default pool.

## Pool subgraph delivery

A tenant can opt a pool into pull-based subgraph delivery with `pull_subgraphs`. The configuration requires a server host and explicit worker names in a pool separate from the server host. Only its configured server host can invoke `Graph` with target `pool:<pool-id>`. Only machines explicitly listed in that pool and currently assigned to it can claim a child. The first eligible worker poll atomically binds the oldest runnable child to that machine. Eligibility requires the worker subgraph and resource capabilities and the exact installed root fingerprint. The worker receives its concrete machine target through the existing subgraph request. The parent retains the original child identity and can reconnect while it queues or runs.

Each pool worker holds one child at a time. Repeated polls return the existing delivery. The worker that claimed the child submits its evidence ZIP to `/api/agent/automation/pool-evidence/{id}/archive` and confirms cleanup with the same SHA-256 at `/api/agent/automation/pool-evidence/{id}/cleanup`. The server checks the byte count, SHA-256 and ZIP paths before persisting the archive receipt. Repeating either submission with the same receipt is idempotent. The retired parent evidence routes return HTTP 404.

The worker can submit both receipts during finalization. The slot becomes available only after the server has verified the archive, accepted the cleanup confirmation, received a known terminal status and confirmed complete native logs. The server retains the assignment across disconnects and restarts. An attempt cancelled or expired before assignment consumes no slot. An assigned worker can fetch hash-addressed question packages configured by the tenant's `pool_package_directory`.

## Tenant resource pools

Each tenant has an independent Pregel Mutex pool served by the existing `/api/agent/automation/resources/` routes. Before switching from the C# `PregelResourceServer` sidecar to the native Go pool, drain all active runs on the old service. The server accepts and ignores the legacy `resource_server_url` field. Workers with multiple memberships resolve resource requests from a tenant ID or an existing run or lease context. A new local run uses the same tenant assignment as its eventual observation, using its local run or task ID before that observation arrives. Named-machine and pool child delivery require the corresponding Worker resource capability.

Resource keys compare case-insensitively and duplicate rules with the same capacity collapse. Capacity must be at least one and must agree with every active claim on that key, including waiters. Admission grants all new keys together. An earlier blocked request holds its place for every needed key while unrelated requests can proceed. A child inherits its ancestors' keys while using capacity for any additional keys. Cross-machine inheritance requires the context in the child's accepted delivery. A releasing parent retains its slots until its last active child ends.

The resource ledger and Run state commit together. The service restores active leases and queue order on restart. Catalog pruning retains runs with active resource requests and their ancestors so terminal reports can release those resources. A disconnect alone keeps existing grants. A terminal Run report withdraws pending requests and releases held leases associated with the Run's remote, local or child identity. Ordinary cancellation lets accepted descendants report their own terminal state after cleanup.

`discard` is the administrator's force-end action when ordinary stopping cannot complete. It immediately marks active runs in the tree as cancelled and revokes their leases, including active descendants of an already terminal root. Reachable Workers receive best-effort stop or discard controls. Before forcing the end of a run on an offline Worker, confirm that the Worker has stopped using the mutex-protected resources. Pool machine slots continue to use the separate archive and cleanup receipt protocol.

Queue deadlines are absolute. Parent queries, dispatch retries and Worker polls commit a child queue timeout and its resource rejection together. This applies to named machines and machine pools. An unaccepted child fails immediately with complete logs. An accepted child receives the timeout on its next poll or resource acquisition and confirms the terminal state. An existing grant, a released lease or evidence of execution takes precedence over the queue deadline.

A resource request checks expired waiters before issuing new grants. The ledger keeps all active entries and up to 256 of the most recently ended requests. The legacy `resources/expire` route remains available to older clients. If the resource entry has aged out, the retained child run can confirm its timeout or the release of a started execution.

## Durability

Each tenant owns `tenants/<tenant>/state.json` and `tenants/<tenant>/runs/<run>/events.jsonl` below the configured data root. State schema version remains 1. Existing run, deployment, schedule, outbox and idempotency fields retain their names and interpretation. Code ownership and executable naming do not require a data migration.

The data root has one process-level writer lock, including across executable updates. State is atomically replaced. Log bytes are durably appended before acknowledgement. Receipts count the original UTF-8 raw line plus LF; CR from a CRLF source stays in the raw line. Repeated batches acknowledge the committed prefix without adding another copy, and restart reconstructs offsets from the journal. An incomplete final journal record is discarded during recovery; an invalid complete record is an error. `logs_complete` confirms transport, independently of execution success.

A repeated run report returns the current receipt without advancing its revision or replacing tenant state when the run and its descendants are unchanged. Terminal reports still commit any required descendant cancellation and lease cleanup.

## Webhook identity

An event enters the durable outbox in the same state transaction as its run transition. Delivery is at least once and ordered per hook; the receiver deduplicates by event ID. The signature is HMAC-SHA256 over the exact UTF-8 bytes of `<Unix-seconds>.<JSON-body>`. The body is unchanged by header branding. Timestamp represents the delivery attempt, while the event ID and event time remain stable across retries; receivers enforce their own replay window.

Hosts configure the webhook header prefix, MCP challenge realm and legacy publication owner. The protocol configuration also owns the forwarded actor/access header names and MCP server display name. The framework has no built-in identities: every field is required, and a configuration without them stops at startup rather than silently changing the headers, realm or owner that an existing receiver or client relies on. The MCP server's existing protocol implementation version remains independent of the artifact release version.

## Publication ledger

`approved_workflows_path` is an external read-only contract. The publishing/review host is the only writer. The service never writes approval, submission or publication state, even when it creates execution-control approvals of its own.

The reader accepts this schema, with a map key opaque to the service:

```json
{"schema":1,"published":{"opaque-publication":{"tenant_id":"orchard","task_id":"mock-task","title":"Mock task","definition_id":"mock-graph"}}}
```

<a id="tenant-script-source"></a>A tenant may bind its own published library: its optional `script_source_url` replaces the global catalog for deployments, and its optional `approved_workflows_path` replaces the global ledger. Unset fields fall back to the global values, so existing tenants are unchanged. A deployment only resolves a task from its own tenant's catalog and only when the package names that tenant as owner, so a parallel library (for example an evaluation question bank) can never deploy into another tenant.

Only `published` can register a workflow, and only in its matching tenant with a nonempty task identity and title. Pending submissions and unrelated fields cannot register work. The definition identity belongs to the publisher; the service does not use it to evaluate code. The publisher atomically replaces the ledger. If an already loaded ledger temporarily cannot be read, the service retains its last admitted catalog rather than exposing unreviewed state; an invalid ledger prevents initial startup.

## Delivery boundary

The repository packs a versioned, static Linux executable with the common Heron version and exact source commit. The archive contains the executable, MIT license and a manifest with file lengths and SHA-256 hashes. It contains no configuration, private paths, credentials or tenant data. Build and delivery use [the package workflow](package-workflow.md).

The consumer pins the artifact version, validates the manifest and hashes, and owns service units, local executable naming, human identity, proxies and private configuration. Building an artifact does not activate a service. Existing unit names, directories, protocol defaults and persistent state can remain unchanged when a consumer switches binaries.
