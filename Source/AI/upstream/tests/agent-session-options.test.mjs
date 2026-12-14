// Anchor: Docs/architecture/extensions.md#本机-agent
import assert from 'node:assert/strict'
import { Readable } from 'node:stream'
import test from 'node:test'
import { apply } from '../agent-protocols/index.mjs'

function fixture() {
  let handler, service
  const records = new Map()
  const model = { provider: 'fixture-provider', model: 'fixture-model' }
  const declarations = [
    { id: 'speed', label: 'Fixture speed', kind: 'toggle', default: false },
    { id: 'mode', label: 'Fixture mode', kind: 'enum', default: 'normal', values: [{ id: 'normal', label: 'Normal' }, { id: 'other', label: 'Other' }] },
  ]
  apply({ provide: (_key, value) => { service = value }, inject() {}, effect: effect => effect(),
    connection: { admit: req => ({ peer: { principal: { kind: req.principal ?? 'owner' } } }) },
    webServer: { register: route => { handler = route.handler; return () => {} } },
    sessionController: {
      configuration: async session => records.get(session) ?? { model },
      saveSessionOption: async (session, route, option, value) => {
        const record = records.get(session) ?? { model, sessionOptions: {} }
        record.sessionOptions[route] = { ...record.sessionOptions[route], [option]: value }; records.set(session, record)
      },
    },
    agents: { protocolFor: provider => provider === 'fixture-provider' ? { protocol: 'fixture-protocol', sessionOptions: async model => model === 'fixture-model' ? declarations : [] } : undefined },
  })
  return { service, declarations, async request(body, { method = 'POST', principal = 'owner' } = {}) {
    const values = { session: 'isolated-session', provider: 'fixture-provider', model: 'fixture-model', ...body }
    const req = Readable.from(method === 'POST' ? [Buffer.from(JSON.stringify(values))] : [])
    Object.assign(req, { method, principal, url: '/heron-ai-session-options?' + new URLSearchParams(values),
      headers: { 'content-type': 'application/json' }, socket: { remoteAddress: '127.0.0.1' } })
    let status, result
    await handler(req, { writeHead: code => { status = code }, end: json => { result = JSON.parse(json) } })
    return { status, result }
  } }
}

test('declared options share one route-scoped read and write path', async () => {
  const f = fixture()
  const initial = await f.request({}, { method: 'GET' })
  assert.equal(initial.status, 200, JSON.stringify(initial.result))
  assert.deepEqual(initial.result.options, f.declarations)
  assert.deepEqual(initial.result.values, { speed: false, mode: 'normal' })
  assert.equal((await f.request({ option: 'speed', value: true })).status, 200)
  assert.equal((await f.request({ option: 'mode', value: 'other' })).status, 200)
  assert.deepEqual(await f.service.snapshot('isolated-session', 'fixture-provider', 'fixture-model'), { speed: true, mode: 'other' })
  assert.deepEqual(await f.service.snapshot('other-session', 'fixture-provider', 'fixture-model'), {})
  assert.deepEqual(await f.service.snapshot('isolated-session', 'other-provider', 'fixture-model'), {})
})

test('unsupported values and unauthorized callers cannot alter session controls', async () => {
  const f = fixture()
  for (const body of [{ option: 'speed', value: 'true' }, { option: 'mode', value: 'missing' }, { option: 'missing', value: true }, { provider: 'missing', option: 'speed', value: true }]) {
    assert.equal((await f.request(body)).status, 400)
  }
  assert.equal((await f.request({ option: 'speed', value: true }, { principal: 'guest' })).status, 403)
  assert.deepEqual(await f.service.snapshot('isolated-session', 'fixture-provider', 'fixture-model'), {})
})


test('a model Provider can declare controls without registering an external Agent driver', async () => {
  const f = fixture()
  const unregister = f.service.register('isolated-model-provider', async () => f.declarations)
  assert.equal((await f.request({ provider: 'isolated-model-provider', option: 'speed', value: true })).status, 200)
  assert.deepEqual(await f.service.snapshot('isolated-session', 'isolated-model-provider', 'fixture-model'), { speed: true })
  unregister()
  assert.equal((await f.request({ provider: 'isolated-model-provider', option: 'speed', value: false })).status, 400)
})


test('session-scoped declarations and confirmed Provider writes share the persistent option route', async () => {
  const f = fixture(), writes = []
  f.service.register('isolated-context-provider', async (model, session) => {
    assert.equal(model, 'fixture-model'); assert.equal(session, 'isolated-session')
    return f.declarations
  }, async (session, model, option, value) => {
    writes.push({ session, model, option, value })
    if (value === 'other') throw Error('fixture refused setting')
  })
  assert.equal((await f.request({ provider: 'isolated-context-provider', option: 'speed', value: true })).status, 200)
  assert.equal(writes.length, 1)
  assert.equal((await f.request({ provider: 'isolated-context-provider', option: 'mode', value: 'other' })).status, 400)
  assert.deepEqual(await f.service.snapshot('isolated-session', 'isolated-context-provider', 'fixture-model'), { speed: true })
})

test('confirmed contextual controls replace an older toolbar choice without repeating the remote write', async () => {
  const f = fixture()
  let writes = 0
  f.service.register('fixture-provider', async () => f.declarations, async () => { writes++ })
  await f.request({ option: 'mode', value: 'other' })
  await f.service.remember('isolated-session', 'fixture-provider', 'mode', 'normal')
  assert.equal(writes, 1)
  assert.equal((await f.service.snapshot('isolated-session', 'fixture-provider', 'fixture-model')).mode, 'normal')
  await f.service.remember('isolated-session', 'other-provider', 'mode', 'other')
  await f.service.remember('isolated-session', 'fixture-provider', 'undeclared', true)
  assert.deepEqual(await f.service.snapshot('isolated-session', 'fixture-provider', 'fixture-model'), { mode: 'normal' })
})
