// Anchor: Docs/architecture/extensions.md#统一额度面板
import assert from 'node:assert/strict'
import { Readable } from 'node:stream'
import test from 'node:test'
import { apply, createQuotaService, startBackgroundScanner } from '../index.mjs'

function createHostFixture(config = {}) {
  const routes = new Map()
  const services = new Map()
  const ownerPeer = { principal: { kind: 'owner' } }
  const sharedPeer = { principal: { kind: 'authorized' } }

  apply({
    provide: (key, value) => services.set(key, value),
    effect: register => register(),
    webServer: { register: route => routes.set(route.path, route) },
    connection: { admit: req => req.admission },
  }, { backgroundScan: false, ...config })

  const quota = services.get('quota')
  assert.ok(quota, 'quota service should be provided')

  async function request(path, {
    method = 'GET',
    admission = { peer: ownerPeer },
    address = '127.0.0.1',
    headers = {},
    body,
  } = {}) {
    const pathname = path.split('?')[0]
    const route = routes.get(pathname) ?? [...routes.values()].find(route =>
      route.kind === 'prefix' && pathname.startsWith(route.path + '/'))
    assert.ok(route, `route ${path} should be registered`)
    const req = Readable.from(body === undefined ? [] : [Buffer.from(JSON.stringify(body))])
    Object.assign(req, { url: path, method, admission, headers, socket: { remoteAddress: address } })
    const result = {}
    await route.handler(req, {
      writeHead: (status, headers) => { result.status = status; result.contentType = headers?.['Content-Type'] },
      end: body => { result.body = result.contentType?.startsWith('application/json') ? JSON.parse(body) : body },
    })
    return result
  }

  return { quota, request, ownerPeer, sharedPeer }
}

test('quota snapshots link to a reachable icon resource for large embedded icons', async () => {
  const icon = Buffer.from('<svg xmlns="http://www.w3.org/2000/svg"><desc>' + 'fixture '.repeat(400) + '</desc></svg>')
  const h = createHostFixture({ icons: { fixture: { src: 'data:image/svg+xml;base64,' + icon.toString('base64') } } })
  h.quota.registerProvider({ id: 'fixture', name: 'Fixture', icon: 'fixture', read: async () => ({ state: 'ready' }) })
  const usage = await h.request('/heron-ai-quota/usage')
  const resource = await h.request('/' + usage.body.providers[0].iconAsset.src)
  assert.equal(resource.status, 200)
  assert.equal(resource.contentType, 'image/svg+xml')
  assert.deepEqual(resource.body, icon)
})

test('quota service registers custom providers, orders them, and isolates failures', async () => {
  const service = createQuotaService()
  const disposeA = service.registerProvider({
    id: 'team-b',
    name: 'Team B',
    order: 20,
    read: async () => ({
      state: 'ready',
      plan: 'Pro',
      metrics: [{ kind: 'percent', label: '5h', usedPercent: 32 }],
    }),
  })
  service.registerProvider({
    id: 'team-a',
    name: 'Team A',
    order: 10,
    read: async () => { throw new Error('上游超时') },
  })

  const snapshots = await service.readAll()
  assert.deepEqual(snapshots.map(item => item.id), ['team-a', 'team-b'])
  assert.equal(snapshots[0].state, 'error')
  assert.equal(snapshots[0].note, '上游超时')
  assert.equal(snapshots[1].state, 'ready')
  assert.equal(snapshots[1].metrics[0].usedPercent, 32)

  disposeA()
  assert.deepEqual((await service.readAll()).map(item => item.id), ['team-a'])
})

test('quota HTTP endpoints restrict access to local owner and persist config updates', async () => {
  const h = createHostFixture()
  let savedToken = ''
  h.quota.registerProvider({
    id: 'custom-token',
    name: 'Custom Token',
    order: 1,
    read: async () => (savedToken
      ? { state: 'ready', summary: '¥10 / ¥100', metrics: [{ kind: 'amount', label: '本月', used: 10, limit: 100, unit: '¥' }] }
      : { state: 'unconfigured', note: '尚未配置' }),
    config: {
      fields: [{ key: 'token', label: 'Token', type: 'secret' }],
      hasSaved: () => Boolean(savedToken),
      save: async values => { savedToken = String(values.token || ''); return { message: '已保存' } },
      clear: async () => { savedToken = ''; return { message: '已清除' } },
    },
  })

  // Non-owner / remote / nonlocal requests are denied
  for (const denied of [
    { admission: { peer: h.sharedPeer } },
    { admission: { rejection: 'unauthenticated' } },
    { headers: { 'x-dsh-model-remote': '1' } },
    { address: '192.0.2.10' },
  ]) {
    assert.equal((await h.request('/heron-ai-quota/usage', denied)).status, 403)
    assert.equal((await h.request('/heron-ai-quota/config', {
      ...denied,
      method: 'POST',
      headers: { 'content-type': 'application/json', ...denied.headers },
      body: { provider: 'custom-token', values: { token: 'secret' } },
    })).status, 403)
  }

  // Local owner reads unconfigured state, saves secret, reads updated snapshot, then clears it
  const initial = await h.request('/heron-ai-quota/usage?provider=custom-token')
  assert.equal(initial.status, 200)
  assert.equal(initial.body.provider.state, 'unconfigured')
  assert.equal(initial.body.provider.configured, false)

  const saved = await h.request('/heron-ai-quota/config', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: { provider: 'custom-token', values: { token: 'pat-123' } },
  })
  assert.equal(saved.status, 200)
  assert.equal(saved.body.ok, true)
  assert.equal(saved.body.snapshot.state, 'ready')
  assert.equal(saved.body.snapshot.configured, true)

  const cleared = await h.request('/heron-ai-quota/config', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: { provider: 'custom-token', action: 'clear' },
  })
  assert.equal(cleared.status, 200)
  assert.equal(cleared.body.snapshot.state, 'unconfigured')
})

test('quota service caches snapshots within TTL, honors force refresh, and supports periodic background scans', async () => {
  const service = createQuotaService({ cacheTtlMs: 5 * 60 * 1000 })
  let calls = 0
  service.registerProvider({
    id: 'cached-provider',
    name: 'Cached',
    read: async () => {
      calls += 1
      return { state: 'ready', summary: `v${calls}` }
    },
  })

  const first = await service.readProvider('cached-provider')
  const second = await service.readProvider('cached-provider')
  assert.equal(calls, 1)
  assert.equal(first.summary, 'v1')
  assert.equal(second.summary, 'v1')

  const forced = await service.readProvider('cached-provider', { force: true })
  assert.equal(calls, 2)
  assert.equal(forced.summary, 'v2')

  const stop = startBackgroundScanner(service, { initialDelayMs: 5, intervalMs: 25 })
  try {
    await new Promise(resolve => setTimeout(resolve, 75))
  } finally {
    stop()
  }
  const callsAfterStop = calls
  assert.ok(callsAfterStop >= 3, `expected background scanner to refresh cache, got ${callsAfterStop} calls`)
  await new Promise(resolve => setTimeout(resolve, 60))
  assert.equal(calls, callsAfterStop, 'scanner should stop invoking reads after dispose')
})

// Anchor: Docs/architecture/extensions.md
test('invalidating quota drops an in-flight snapshot from before an Agent install', async () => {
  const service = createQuotaService()
  let finishOldRead
  const oldRead = new Promise(resolve => { finishOldRead = resolve })
  let calls = 0
  service.registerProvider({ id: 'mock', read: () => ++calls === 1 ? oldRead : { state: 'ready', summary: 'fresh' } })
  const pending = service.readProvider('mock')
  service.invalidate('mock')
  assert.equal((await service.readProvider('mock')).summary, 'fresh')
  finishOldRead({ state: 'unavailable', note: 'old' })
  await pending
  assert.equal((await service.readProvider('mock')).summary, 'fresh')
  assert.equal(calls, 2)
})
