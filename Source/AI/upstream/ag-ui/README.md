# AG-UI Agent Protocol

Public HTTP Agent protocol with catalog registration, shared session controls, streaming activity and durable continuation. Load `@common/agent-protocols` first; configure the endpoint, credential reference and model entries in this package's provider settings. Credentials resolve through `ctx.credentials` on each request. No vendor endpoint is bundled.

- [Ownership, stream settlement and continuation](../../Docs/architecture/extensions.md)
- [Provider extension contract](index.d.mts): request/event adapters, authentication, models and options
- [Protocol events](https://docs.ag-ui.com/concepts/events)

Secondary surfaces use `ctx.agui.stream()` with their own checkpoint/activity callbacks. Native sessions use the shared persistent service. Servers that require natural EOF after their done marker may opt into `drainAfterDone`.
