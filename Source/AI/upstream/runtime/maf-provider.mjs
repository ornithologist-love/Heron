import { createHash } from 'node:crypto'
import { debuglog } from 'node:util'

const debug = debuglog('heron-maf')
// Schemastery materializes missing dicts as {}, including inside compat.
const configured = value => value != null &&
  (typeof value !== 'object' || Object.values(value).some(configured))

// Preserve the host transport whenever a route needs request hooks, replay blocks
// or controls that the shared .NET OpenAI clients cannot represent.
export async function webModel(ctx, request, agent, tools) {
  const service = ctx.heronAiAcp
  const profile = service.nativeProfile?.(request.provider)
  const model = profile?.models?.find?.(item => item.id === request.model)
  const local = !service.options.automation && !service.modelGateway && !service.isRemoteRequest?.()
  const policy = local && ctx.get('sandboxPolicy')?.resolve({ session: agent.session })
  const allowed = name => tools.some(tool => tool.name === name)
  const full = policy?.mode === 'danger-full-access'
  const window = model?.contextWindow ?? profile?.defaultContextWindow ?? 131072
  const output = Math.min(request.maxTokens ?? Infinity, model?.maxTokens ?? profile?.defaultMaxTokens ?? 8192, Math.floor(window / 2))
  const web = {
    window, output,
    route: createHash('sha256').update(JSON.stringify([profile?.baseURL, profile?.api])).digest('hex'),
    memory: (full || policy?.mode === 'workspace-write') && !!ctx.get('approval'),
    skills: !!policy && allowed('skill') && !!process.env.HERON_MAF_SKILLS,
    // The full-access preset uses approval=never, which rejects an explicit MAF approval.
    mcp: policy?.mode === 'workspace-write' && allowed('search_mcp_tools')
      && !!ctx.get('approval') && !!ctx.get('mcpManagerIntegration')
      && !!(process.env.HERON_MAF_MCP_CONFIG || process.env.HERON_MAF_MCP_URL),
    workspace: policy?.workspaceRoot,
  }
  const fallback = reason => {
    debug('Host adapter selected (%s)', reason)
    return web
  }
  if (!local) return fallback('host policy')
  if (!model) return fallback('external catalog')
  if (service.providerTransport?.(request.provider)) return fallback('custom transport')
  if (configured(profile.headers) || configured(profile.retryPolicy)) return fallback('HTTP options')
  if (profile.modelOverrides?.[model.id] || model.baseURL || model.api || configured(model.headers) || configured(model.compat))
    return fallback('model overrides')
  if (profile.reasoning || profile.cacheRetention || profile.transport || profile.timeoutMs ||
    Object.entries(profile.compat ?? {}).some(([key, value]) => key !== 'supportsDeveloperRole' && configured(value)))
    return fallback('provider options')
  if (!profile.apiKeyEnv || !profile.baseURL || !['openai-completions', 'openai-responses'].includes(profile.api)) return fallback('API or credential source')
  if (request.reasoningEffort != null || request.temperature != null || request.topP != null || request.stop?.length)
    return fallback('generation controls')
  if (request.messages.some(m => m.source?.kind !== 'tool-registry' &&
    (!['user', 'assistant', 'system'].includes(m.role) || m.source?.replayState != null ||
      m.content.some(b => b.type !== 'text')))) return fallback('native blocks')
  const url = new URL(profile.baseURL)
  if (url.username || url.password || url.search || url.hash ||
    !(url.protocol === 'https:' || url.protocol === 'http:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname))) return fallback('endpoint')
  const credential = await ctx.get('credentials')?.resolve(profile.apiKeyEnv)
  if (!credential?.value) return fallback('credential service')
  debug('Managed model transport selected')
  return { ...web, endpoint: url.href, api: profile.api, key: credential.value }
}
