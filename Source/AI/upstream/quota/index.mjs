import { readFileSync } from 'node:fs'

export const name = 'quota'
export const inject = ['webServer', 'connection']

const USAGE_PATH = '/heron-ai-quota/usage'
const CONFIG_PATH = '/heron-ai-quota/config'
const RESET_PATH = '/heron-ai-quota/reset'
const ICON_PREFIX = '/heron-ai-quota/icon'
const INLINE_ICON_LIMIT = 2048
const LOOPBACK = new Set(['127.0.0.1', '::1', '::ffff:127.0.0.1'])
const DEFAULT_SCAN_INTERVAL_MS = 5 * 60 * 1000
const DEFAULT_INITIAL_SCAN_DELAY_MS = 3_000
const MAX_BODY_BYTES = 16 * 1024
const AGENT_ICONS = Object.fromEntries(['antigravity', 'codex', 'cursor'].map(id => [
  id, { src: 'data:image/svg+xml;base64,' + readFileSync(new URL(`../../packages/dsh-web/clients/quota/assets/${id}.svg`, import.meta.url)).toString('base64'),
    monochrome: true, ...(id === 'antigravity' ? { color: '#3186ff' } : {}) },
]))

function sendJson(res, status, value) {
  res.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' })
  res.end(JSON.stringify(value))
}

function isAuthorizedOwner(admitRequest, req) {
  const admission = admitRequest(req)
  if (!admission || 'rejection' in admission) return false
  return admission.peer?.principal?.kind === 'owner'
    && req.headers['x-dsh-model-remote'] === undefined
    && LOOPBACK.has(req.socket?.remoteAddress)
}

async function readJsonBody(req) {
  let size = 0
  const chunks = []
  for await (const chunk of req.iterator({ destroyOnReturn: false })) {
    size += chunk.length
    if (size > MAX_BODY_BYTES) {
      req.resume()
      throw Object.assign(new Error('Request body too large'), { status: 413 })
    }
    chunks.push(chunk)
  }
  try {
    return JSON.parse(Buffer.concat(chunks).toString('utf8'))
  } catch {
    throw Object.assign(new Error('Invalid JSON body'), { status: 400 })
  }
}

function sanitizeConfigMeta(config) {
  if (!config) return null
  return {
    title: typeof config.title === 'string' ? config.title : undefined,
    description: typeof config.description === 'string' ? config.description : undefined,
    links: Array.isArray(config.links)
      ? config.links.filter(item => item?.label && item?.url).map(({ label, url }) => ({ label, url }))
      : [],
    steps: Array.isArray(config.steps) ? config.steps.filter(step => typeof step === 'string') : [],
    fields: Array.isArray(config.fields)
      ? config.fields.filter(field => field?.key && field?.label).map(field => ({
        key: String(field.key),
        label: String(field.label),
        type: field.type === 'secret' ? 'secret' : 'text',
        placeholder: typeof field.placeholder === 'string' ? field.placeholder : '',
        hint: typeof field.hint === 'string' ? field.hint : '',
      }))
      : [],
    canClear: typeof config.clear === 'function',
  }
}

function normalizeSnapshot(provider, raw, configured) {
  const state = ['ready', 'unconfigured', 'unavailable', 'error'].includes(raw?.state)
    ? raw.state
    : (raw?.error ? 'error' : 'ready')
  return {
    id: provider.id,
    name: provider.name,
    icon: provider.icon ?? 'default',
    ...(provider.iconAsset ? { iconAsset: provider.iconAsset } : {}),
    badge: raw?.badge ?? provider.badge ?? null,
    order: Number.isFinite(provider.order) ? provider.order : 50,
    state,
    plan: typeof raw?.plan === 'string' && raw.plan ? raw.plan : null,
    summary: typeof raw?.summary === 'string' && raw.summary ? raw.summary : null,
    note: typeof raw?.note === 'string' && raw.note
      ? raw.note
      : (typeof raw?.error === 'string' && raw.error ? raw.error : null),
    warning: typeof raw?.warning === 'string' && raw.warning ? raw.warning : null,
    resetsAt: typeof raw?.resetsAt === 'string' && raw.resetsAt ? raw.resetsAt : null,
    unlimited: raw?.unlimited === true,
    metrics: Array.isArray(raw?.metrics) ? raw.metrics : [],
    ...(Number.isFinite(raw?.resetCredits?.availableCount) ? { resetCredits: {
      availableCount: Math.max(0, Math.floor(raw.resetCredits.availableCount)),
      nextExpiresAt: typeof raw.resetCredits.nextExpiresAt === 'string' ? raw.resetCredits.nextExpiresAt : null,
      canRedeem: typeof provider.redeemReset === 'function' && raw.resetCredits.canRedeem === true,
    } } : {}),
    configured: Boolean(configured),
    hasConfig: Boolean(provider.config),
    config: sanitizeConfigMeta(provider.config),
    updatedAt: Date.now(),
  }
}

export function createQuotaService({ cacheTtlMs = DEFAULT_SCAN_INTERVAL_MS, icons = {}, serveIconUrl } = {}) {
  const providers = new Map()
  const cache = new Map()
  const pending = new Map()
  const resetting = new Set()

  function resolveIconAsset(icon) {
    const raw = Object.hasOwn(icons, icon) ? icons[icon] : Object.hasOwn(AGENT_ICONS, icon) ? AGENT_ICONS[icon] : undefined
    if (!raw || typeof raw.src !== 'string') return raw
    if (typeof serveIconUrl === 'function' && raw.src.startsWith('data:') && raw.src.length > INLINE_ICON_LIMIT) {
      const url = serveIconUrl(icon, raw.src)
      if (url) return { ...raw, src: url }
    }
    return raw
  }

  function registerProvider(descriptor) {
    if (!descriptor || typeof descriptor.id !== 'string' || !descriptor.id.trim()) {
      throw new Error('Quota provider requires a non-empty string id')
    }
    if (typeof descriptor.read !== 'function') {
      throw new Error(`Quota provider "${descriptor.id}" requires a read() function`)
    }
    const id = descriptor.id.trim()
    const icon = descriptor.icon ?? 'default'
    const entry = {
      id,
      name: typeof descriptor.name === 'string' && descriptor.name.trim() ? descriptor.name.trim() : id,
      icon,
      iconAsset: resolveIconAsset(icon),
      badge: descriptor.badge ?? null,
      order: Number.isFinite(descriptor.order) ? descriptor.order : 50,
      read: descriptor.read,
      redeemReset: descriptor.redeemReset,
      config: descriptor.config ?? null,
    }
    providers.set(id, entry)
    invalidate(id)
    return () => {
      if (providers.get(id) === entry) {
        providers.delete(id)
        cache.delete(id)
        pending.delete(id)
      }
    }
  }

  function sortedProviders() {
    return [...providers.values()].sort((a, b) => (a.order - b.order) || a.name.localeCompare(b.name))
  }

  function invalidate(id) {
    if (id) {
      cache.delete(id)
      pending.delete(id)
    } else {
      cache.clear()
      pending.clear()
    }
  }

  async function readProvider(id, { force = false } = {}) {
    const provider = providers.get(id)
    if (!provider) return null
    const cached = cache.get(id)
    if (!force && cached && Date.now() - cached.updatedAt < cacheTtlMs) {
      return cached
    }
    let operation = pending.get(id)
    if (!operation) {
      operation = (async () => {
        const configured = typeof provider.config?.hasSaved === 'function'
          ? Boolean(await Promise.resolve(provider.config.hasSaved()).catch(() => false))
          : false
        try {
          const raw = await provider.read()
          return normalizeSnapshot(provider, raw, raw?.configured ?? configured)
        } catch (error) {
          const message = /^[\u3400-\u9fff]/.test(error?.message ?? '')
            ? error.message
            : (error?.message || '额度读取失败')
          return normalizeSnapshot(provider, { state: 'error', note: message }, configured)
        }
      })().then(snapshot => {
        if (pending.get(id) === operation) {
          pending.delete(id)
          cache.set(id, snapshot)
        }
        return snapshot
      })
      pending.set(id, operation)
    }
    return await operation
  }

  async function readAll({ force = false } = {}) {
    const list = sortedProviders()
    const snapshots = await Promise.all(list.map(provider => readProvider(provider.id, { force })))
    return snapshots.filter(Boolean)
  }

  function readAllFast() {
    const list = sortedProviders()
    const now = Date.now()
    const snapshots = []
    let refreshing = false
    for (const provider of list) {
      const cached = cache.get(provider.id)
      if (cached) {
        snapshots.push(cached)
        if (now - cached.updatedAt >= cacheTtlMs) {
          refreshing = true
          void readProvider(provider.id, { force: false }).catch(() => {})
        }
      } else {
        refreshing = true
        void readProvider(provider.id, { force: false }).catch(() => {})
      }
    }
    return { providers: snapshots, refreshing }
  }

  async function redeemReset(id, requestId) {
    const provider = providers.get(id)
    if (typeof provider?.redeemReset !== 'function') {
      throw Object.assign(new Error('该渠道不支持重置额度'), { status: 404 })
    }
    if (resetting.has(id)) throw Object.assign(new Error('正在重置，请稍候'), { status: 409 })
    resetting.add(id)
    try {
      await pending.get(id)
      const message = await provider.redeemReset(requestId)
      await pending.get(id)
      invalidate(id)
      return { message, snapshot: await readProvider(id, { force: true }) }
    } finally {
      resetting.delete(id)
    }
  }

  async function saveConfig(id, action, values) {
    const provider = providers.get(id)
    if (!provider?.config) {
      throw Object.assign(new Error('该额度渠道不支持配置'), { status: 404 })
    }
    let result
    if (action === 'clear') {
      if (typeof provider.config.clear !== 'function') {
        throw Object.assign(new Error('该渠道不支持清除配置'), { status: 400 })
      }
      result = await provider.config.clear()
    } else {
      if (typeof provider.config.save !== 'function') {
        throw Object.assign(new Error('该渠道不支持保存配置'), { status: 400 })
      }
      result = await provider.config.save(values && typeof values === 'object' ? values : {})
    }
    invalidate(id)
    const snapshot = await readProvider(id, { force: true })
    return {
      ok: true,
      message: typeof result?.message === 'string' ? result.message : undefined,
      snapshot,
    }
  }

  return {
    registerProvider,
    listProviders: () => sortedProviders().map(provider => ({
      id: provider.id,
      name: provider.name,
      icon: provider.icon,
      badge: provider.badge,
      order: provider.order,
      hasConfig: Boolean(provider.config),
    })),
    readProvider,
    readAll,
    readAllFast,
    invalidate,
    saveConfig,
    redeemReset,
  }
}

export function startBackgroundScanner(service, {
  intervalMs = DEFAULT_SCAN_INTERVAL_MS,
  initialDelayMs = DEFAULT_INITIAL_SCAN_DELAY_MS,
} = {}) {
  let stopped = false
  let intervalHandle = null
  let initialHandle = null

  const scan = (force) => {
    if (stopped) return
    void service.readAll({ force }).catch(() => {})
  }

  if (initialDelayMs >= 0) {
    initialHandle = setTimeout(() => {
      initialHandle = null
      scan(false)
    }, initialDelayMs)
    initialHandle.unref?.()
  }

  if (intervalMs > 0) {
    intervalHandle = setInterval(() => scan(true), intervalMs)
    intervalHandle.unref?.()
  }

  return () => {
    stopped = true
    if (initialHandle) clearTimeout(initialHandle)
    if (intervalHandle) clearInterval(intervalHandle)
    initialHandle = null
    intervalHandle = null
  }
}

export function apply(ctx, config = {}) {
  const scanIntervalMs = Number.isFinite(config?.scanIntervalMs) && config.scanIntervalMs > 0
    ? config.scanIntervalMs
    : DEFAULT_SCAN_INTERVAL_MS
  const iconBlobs = new Map()
  const serveIconUrl = (icon, dataUri) => {
    const match = /^data:([^;,]+);base64,(.+)$/.exec(dataUri)
    if (!match) return null
    const key = String(icon).replace(/[^a-zA-Z0-9._-]/g, '_')
    if (!iconBlobs.has(key)) {
      iconBlobs.set(key, { contentType: match[1], body: Buffer.from(match[2], 'base64') })
    }
    return `${ICON_PREFIX.slice(1)}/${encodeURIComponent(key)}`
  }
  const service = createQuotaService({ cacheTtlMs: scanIntervalMs, icons: config?.icons, serveIconUrl })
  ctx.provide('quota', service)

  let admitThroughAuth
  if (typeof ctx.inject === 'function') {
    ctx.inject(['connection.authentication'], authCtx => {
      admitThroughAuth = req => authCtx.connection.admit(req)
    })
  }
  const admitRequest = req => (admitThroughAuth ? admitThroughAuth(req) : ctx.connection.admit(req))

  if (config?.backgroundScan !== false) {
    ctx.effect(() => startBackgroundScanner(service, {
      intervalMs: scanIntervalMs,
      initialDelayMs: Number.isFinite(config?.initialScanDelayMs) ? config.initialScanDelayMs : DEFAULT_INITIAL_SCAN_DELAY_MS,
    }))
  }

  ctx.effect(() => ctx.webServer.register({
    kind: 'exact',
    path: USAGE_PATH,
    async handler(req, res) {
      if (!isAuthorizedOwner(admitRequest, req)) {
        return sendJson(res, 403, { error: '额度仅对本机已登录用户开放' })
      }
      if (req.method !== 'GET') {
        return sendJson(res, 405, { error: '此接口仅支持 GET' })
      }
      const url = new URL(req.url, 'http://localhost')
      const force = url.searchParams.get('force') === '1'
      const fast = url.searchParams.get('fast') === '1'
      const providerId = url.searchParams.get('provider')
      if (providerId) {
        const snapshot = await service.readProvider(providerId, { force })
        if (!snapshot) return sendJson(res, 404, { error: '未知额度渠道' })
        return sendJson(res, 200, { provider: snapshot })
      }
      if (fast && !force) {
        return sendJson(res, 200, service.readAllFast())
      }
      const providers = await service.readAll({ force })
      return sendJson(res, 200, { providers })
    },
  }))

  ctx.effect(() => ctx.webServer.register({
    kind: 'prefix',
    path: ICON_PREFIX,
    handler(req, res) {
      if (req.method !== 'GET') {
        res.writeHead(405)
        res.end()
        return
      }
      const url = new URL(req.url, 'http://localhost')
      const key = decodeURIComponent(url.pathname.slice(ICON_PREFIX.length + 1))
      const blob = iconBlobs.get(key)
      if (!blob) {
        res.writeHead(404)
        res.end()
        return
      }
      res.writeHead(200, {
        'Content-Type': blob.contentType,
        'Cache-Control': 'public, max-age=86400, immutable',
      })
      res.end(blob.body)
    },
  }))

  ctx.effect(() => ctx.webServer.register({
    kind: 'exact',
    path: RESET_PATH,
    async handler(req, res) {
      if (!isAuthorizedOwner(admitRequest, req)) return sendJson(res, 403, { error: '仅本机账号所有者可重置额度' })
      if (req.method !== 'POST') return sendJson(res, 405, { error: '此接口仅支持 POST' })
      if (req.headers['content-type']?.split(';')[0].trim().toLowerCase() !== 'application/json') {
        return sendJson(res, 415, { error: 'Expected application/json' })
      }
      try {
        const body = await readJsonBody(req)
        if (typeof body?.provider !== 'string' || typeof body?.requestId !== 'string'
            || !/^[a-f0-9-]{36}$/i.test(body.requestId)) return sendJson(res, 400, { error: '无效的重置请求' })
        return sendJson(res, 200, await service.redeemReset(body.provider, body.requestId))
      } catch (error) {
        return sendJson(res, error.status ?? 502, { error: error.message })
      }
    },
  }))

  ctx.effect(() => ctx.webServer.register({
    kind: 'exact',
    path: CONFIG_PATH,
    async handler(req, res) {
      if (!isAuthorizedOwner(admitRequest, req)) {
        return sendJson(res, 403, { error: '配置仅对本机已登录用户开放' })
      }
      if (req.method !== 'POST') {
        return sendJson(res, 405, { error: '此接口仅支持 POST' })
      }
      if (req.headers['content-type']?.split(';')[0].trim().toLowerCase() !== 'application/json') {
        return sendJson(res, 415, { error: 'Expected application/json' })
      }
      try {
        const body = await readJsonBody(req)
        if (typeof body?.provider !== 'string' || !body.provider) {
          return sendJson(res, 400, { error: '缺少 provider 参数' })
        }
        const action = body.action === 'clear' ? 'clear' : 'save'
        const outcome = await service.saveConfig(body.provider, action, body.values)
        return sendJson(res, 200, outcome)
      } catch (error) {
        const status = Number.isInteger(error?.status) ? error.status : 400
        return sendJson(res, status, { error: error?.message || '配置保存失败' })
      }
    },
  }))
}
