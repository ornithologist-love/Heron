// Provider selection and registration from web/web. Use the Cordis service directly, without RPC.
import { Service } from '@deepseek-ai/cordis'
import z from '@deepseek-ai/schemastery'
import { HarnessError } from './messages.mjs'

export class WebError extends HarnessError {}

const DEEPSEEK_MODEL_ROUTES = new Set([
  'deepseek-official',
  'deepseek-account'
])
const DEEPSEEK_ROUTE_SEARCH_PROVIDER = 'deepseek-official'
const OTHER_ROUTE_SEARCH_PROVIDER = 'deepseek-search-api'

export class WebProviderRegistry extends Service {
  static Config = z.object({
    searchProvider: z.string().volatile(),
    fetchProvider: z.string().volatile()
  })
  searchProviders = new Map()
  fetchProviders = new Map()
  searchProviderEnv
  fetchProviderEnv
  constructor(ctx, config) {
    super(ctx, 'web')
    this.config = config
    this.searchProviderEnv = process.env.DSH_WEB_SEARCH_PROVIDER
    this.fetchProviderEnv = process.env.DSH_WEB_FETCH_PROVIDER
  }
  registerSearchProvider(provider) {
    return this.registerProvider(this.searchProviders, provider)
  }
  registerFetchProvider(provider) {
    return this.registerProvider(this.fetchProviders, provider)
  }
  registerProvider(store, provider) {
    if (store.has(provider.id)) {
      throw new WebError(`a web provider with id "${provider.id}" is already registered`, 'WEB_DUPLICATE_PROVIDER')
    }
    const emitChanged = () => {
      this.emitProvidersChanged()
    }
    const dispose = this.ctx.effect(function* () {
      store.set(provider.id, provider)
      emitChanged()
      yield () => {
        store.delete(provider.id)
        emitChanged()
      }
    }, 'web.registerProvider()')
    return () => void dispose()
  }
  listProviders() {
    return {
      search: [
        ...this.searchProviders.values()
      ].map(providerInfo),
      fetch: [
        ...this.fetchProviders.values()
      ].map(providerInfo)
    }
  }
  emitProvidersChanged() {
    for (const listener of this.ctx.events.dispatch('emit', [
      'web/providers-changed'
    ])) {
      try {
        const returned = listener()
        void Promise.resolve(returned).catch((error) => {
          this.warnListenerFailure(error)
        })
      } catch (error) {
        this.warnListenerFailure(error)
      }
    }
  }
  warnListenerFailure(error) {
    this.ctx.logger.warn('web: a web/providers-changed listener failed')
    this.ctx.logger.warn(error)
  }
  async search(request, signal) {
    const result = await this.selectSearchProvider(request.llmProvider).search(request, signal)
    return capSources(result, request.maxResults)
  }
  async searchReady(llmProvider) {
    return await selectedProviderReady(() => this.selectSearchProvider(llmProvider), llmProvider)
  }
  selectSearchProvider(llmProvider) {
    const configuredId = this.config.searchProvider.get() ?? this.searchProviderEnv
    const preferredId = llmProvider !== undefined && DEEPSEEK_MODEL_ROUTES.has(llmProvider) ? DEEPSEEK_ROUTE_SEARCH_PROVIDER : OTHER_ROUTE_SEARCH_PROVIDER
    return resolveProvider({
      providers: this.searchProviders,
      preferredId,
      ...configuredId !== undefined ? {
        configuredId
      } : {}
    })
  }
  async fetch(request, signal) {
    return await this.selectFetchProvider().fetch(request, signal)
  }
  async fetchReady(llmProvider) {
    return await selectedProviderReady(() => this.selectFetchProvider(), llmProvider)
  }
  selectFetchProvider() {
    const configuredId = this.config.fetchProvider.get() ?? this.fetchProviderEnv
    return resolveProvider({
      providers: this.fetchProviders,
      ...configuredId !== undefined ? {
        configuredId
      } : {}
    })
  }
}

function providerInfo(provider) {
  return {
    id: provider.id,
    ...provider.title === undefined ? {} : {
      title: provider.title
    },
    ...provider.description === undefined ? {} : {
      description: provider.description
    }
  }
}
async function selectedProviderReady(select, llmProvider) {
  let provider
  try {
    provider = select()
  } catch (_selectionFailure) {
    return true
  }
  return await provider.ready?.(llmProvider) ?? true
}

function resolveProvider(selection) {
  const { configuredId, providers } = selection
  if (configuredId !== undefined) {
    const provider = providers.get(configuredId)
    if (!provider) {
      throw new WebError(`configured web provider "${configuredId}" is not registered`, 'WEB_PROVIDER_CONFIGURED_MISSING')
    }
    if (!provider.available()) {
      throw new WebError(`configured web provider "${configuredId}" is registered but unavailable`, 'WEB_PROVIDER_CONFIGURED_UNAVAILABLE')
    }
    return provider
  }
  const usable = [
    ...providers.values()
  ].filter((provider) => provider.available())
  const preferred = usable.find((provider) => provider.id === selection.preferredId)
  if (preferred !== undefined) return preferred
  const [single] = usable
  if (single === undefined) {
    throw new WebError('no usable web provider is registered', 'WEB_PROVIDER_UNAVAILABLE')
  }
  if (usable.length > 1) {
    const ids = usable.map((provider) => provider.id).join(', ')
    throw new WebError(`multiple usable web providers are registered (${ids}); configure one explicitly`, 'WEB_PROVIDER_AMBIGUOUS')
  }
  return single
}

function capSources(result, maxResults) {
  if (maxResults === undefined || result.sources.length <= maxResults) return result
  return {
    ...result,
    sources: result.sources.slice(0, maxResults),
    truncated: true
  }
}
export default WebProviderRegistry
