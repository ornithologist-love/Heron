// One native adapter combines the deployment catalog and editable provider profiles.
import * as PiAI from '@deepseek-ai/dsh-llm-pi-ai'

export const Config = PiAI.Config
export const inject = ['llm', 'heronAIAcp', 'settings']
export function apply(ctx, config) {
  let lastUser, lastDeployment, lastLocal, current
  const declared = config.providers
  // Keep the loader's volatile reference protocol, including updates, while
  // exposing the same resolved routes to the adapter and Settings.describe.
  const providers = Object.create(declared)
  Object.defineProperty(providers, 'get', { value: () => {
    const user = declared.get(), gateway = ctx.heronAIAcp.modelGateway
    const deployment = gateway?.isRemoteRequest() ? ctx.heronAIAcp.remoteRoutes : ctx.heronAIAcp.routes
    if (current === undefined || user !== lastUser || deployment !== lastDeployment || ctx.heronAIAcp.routes !== lastLocal) {
      lastUser = user; lastDeployment = deployment; lastLocal = ctx.heronAIAcp.routes
      current = Object.freeze(gateway?.exclusive ? { ...deployment } : { ...user, ...ctx.heronAIAcp.routes, ...deployment })
    }
    return current
  } })
  config.providers = providers
  // Select the exact same volatile profile as pi-ai, including user overrides.
  ctx.effect(() => {
    const profile = id => providers.get()[id]
    ctx.heronAIAcp.nativeProfile = profile
    return () => {
      if (ctx.heronAIAcp.nativeProfile === profile) delete ctx.heronAIAcp.nativeProfile
    }
  }, 'heron-ai-native-models.profile')
  PiAI.apply(ctx, config)
  ctx.effect(() => ctx.heronAIAcp.observeRoutes(() => {
    ctx.emit('loader/volatile-update', [['providers']])
    const descriptor = ctx.settings.describe().find(item => item.ns === ctx.fiber.entry.options.id)
    if (descriptor) ctx.emit('settings/document-updated', descriptor.ns, descriptor.revision)
  }), 'heron-ai-native-models.catalog')
}
