import Schema from '@deepseek-ai/schemastery'
import { LlmError } from '@deepseek-ai/dsh-llm'
import { runAgui } from './protocol.mjs'
export { runAgui, AguiError } from './protocol.mjs'

export const name = 'heron-ai-ag-ui'
export const inject = ['llm', 'agents', 'credentials', 'agentSessionOptions', 'workingDirectory']
export const Config = Schema.object({ providers: Schema.dict(Schema.object({
  name: Schema.string(), endpoint: Schema.string().required(), credential: Schema.string(),
  models: Schema.array(Schema.object({ id: Schema.string().required(), name: Schema.string() })).default([]),
})).default({}).volatile() })

export function apply(ctx, config = {}) {
  const providers = new Map()
  const service = {
    register(provider) {
      if (providers.has(provider.id)) throw Error('AG-UI Provider already registered: ' + provider.id)
      let pending
      const models = () => pending ??= Promise.resolve().then(() => provider.listModels ? provider.listModels() : provider.models ?? [])
        .then(items => items.map(item => ({ ...item, name: item.name ?? item.id, provider: provider.id, inputModalities: ['text'] })))
        .catch(error => { pending = undefined; throw error })
      const catalog = { providerInfo: id => ({ id, name: provider.name ?? id }), listModels: models,
        async resolveModel(_provider, id) {
          const model = (await models()).find(model => model.id === id)
          if (!model) throw Error('Model unavailable in the AG-UI Provider catalog')
          return model
        } }
      const describe = async model => provider.sessionOptions?.(model) ?? []
      const driver = { protocol: 'ag-ui', supportsSteering: false, sessionOptions: describe,
        async *run({ agent, request, reportActivity }) {
          try {
            yield* service.stream(provider.id, { ...request, cwd: ctx.workingDirectory.get(agent.session),
              options: await ctx.agentSessionOptions.snapshot(agent.session.id, provider.id, request.model),
              continuation: await ctx.agentSessionOptions.state(agent.session.id, provider.id), reportActivity,
              checkpoint: state => ctx.agentSessionOptions.checkpoint(agent.session.id, provider.id, state) })
          } catch (error) {
            if (request.signal?.aborted) throw error
            throw LlmError.fromFailure({ code: error.code ?? 'AGUI_RUN_FAILED', message: error.message }, { cause: error })
          }
        } }
      const releases = []
      try {
        releases.push(ctx.llm.registerAgentCatalog([provider.id], catalog))
        releases.push(ctx.agents.registerProtocol(provider.id, driver))
        releases.push(ctx.agentSessionOptions.register(provider.id, describe))
        providers.set(provider.id, { provider, catalog, models, refresh: () => { pending = undefined } })
      } catch (error) { for (const release of releases.reverse()) release(); throw error }
      let disposed = false
      return () => {
        if (disposed) return
        disposed = true
        providers.delete(provider.id)
        for (const release of releases.reverse()) release()
      }
    },
    hasProvider(id) { return providers.has(id) },
    async models(id) { return await providers.get(id).models() },
    async options(id, model) { return await providers.get(id).provider.sessionOptions?.(model) ?? [] },
    refresh(id) { const entry = providers.get(id); entry?.provider.refresh?.(); entry?.refresh(); ctx.emit('llm/models-updated', id) },
    stream(id, input) { const entry = providers.get(id); if (!entry) throw Error('Unknown AG-UI Provider'); return runAgui(entry.provider, input, { credentials: ctx.credentials }) },
  }
  ctx.provide('agui', service)
  const configured = new Map()
  const sync = () => {
    const values = typeof config.providers?.get === 'function' ? config.providers.get() : config.providers ?? {}
    for (const [id, entry] of configured) if (entry.fingerprint !== JSON.stringify(values[id])) {
      entry.release(); configured.delete(id)
    }
    for (const [id, provider] of Object.entries(values)) if (!configured.has(id))
      configured.set(id, { fingerprint: JSON.stringify(provider), release: service.register({ ...provider, id }) })
  }
  sync()
  ctx.effect(() => () => { for (const entry of configured.values()) entry.release(); configured.clear() })
  ctx.on('loader/volatile-update', sync)
  ctx.inject(['settings'], scope => scope.effect(() => scope.settings.configure({ auto: true }, ctx.fiber)))
}
