// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import test from 'node:test'
import { apply } from '../runtime/maf.mjs'
import { webModel } from '../runtime/maf-provider.mjs'
import { openTools } from '../runtime/maf-tools.mjs'

test('native model routes acquire the Harness driver without replacing external agent owners', async () => {
  const drivers = new Map()
  const providers = [{ id: 'local' }]
  let update, dispose
  apply({
    on: (_, listener) => { update = listener },
    effect: setup => { dispose = setup() },
    llm: { listProviders: () => providers },
    agents: {
      protocolFor: id => drivers.get(id),
      registerProtocol(id, driver) { drivers.set(id, driver); return () => drivers.delete(id) }
    }
  })
  await Promise.resolve()
  assert.equal(drivers.get('local').protocol, 'maf')
  assert.equal(drivers.get('local').supportsSteering, true)
  providers.splice(0, 1, { id: 'external' })
  update()
  const external = { protocol: 'other' }
  drivers.set('external', external)
  await Promise.resolve()
  assert.equal(drivers.has('local'), false)
  dispose()
  assert.equal(drivers.get('external'), external)
})

test('native tool bridge enforces scoped visibility and never dispatches alternate schedulers', async () => {
  const definitions = new Map([['allowed', {}], ['workflow', {}]])
  const calls = []
  const toolSet = { view: () => definitions, dispose() {} }
  const agent = {}
  const tools = await openTools({ tools: {
    resolve: async () => toolSet,
    async execute(input) {
      assert.equal(input.agent, agent)
      assert.equal(input.toolSet, toolSet)
      calls.push(...input.calls)
      return { results: [{ result: { content: [{ type: 'text', text: 'reply' }], isError: false } }],
        additionalContexts: [], concluded: false }
    }
  } }, { agent, reportActivity() {}, request: { signal: new AbortController().signal,
    tools: ['allowed', 'workflow', 'hidden'].map(name => ({ name, parameters: {} })) } })
  assert.deepEqual(tools.tools.map(t => t.name), ['allowed'])
  for (const name of ['workflow', 'hidden', 'allowed']) await tools.invoke({ name, callId: name, arguments: {} })
  tools.dispose()
  assert.deepEqual(calls.map(c => c.name), ['allowed'])
})

test('discovery admits newly visible MCP functions only and revocation prevents dispatch', async () => {
  const search = { name: 'search_mcp_tools' }
  const name = 'mcp__fixture__echo'
  let visible = new Map([[search.name, search]])
  let dispatched = 0
  const tools = await openTools({ tools: {
    resolve: async () => {
      const admitted = visible
      return { view: () => admitted, dispose() {} }
    },
    schemas: (_, set) => [...set.view().values()],
    async execute() {
      dispatched++
      return { results: [{ result: { content: 'ok', isError: false } }], additionalContexts: [], concluded: false }
    },
  } }, { agent: {}, reportActivity() {}, request: { signal: new AbortController().signal, tools: [search] } })
  const call = { name, callId: 'mock', arguments: {} }
  assert.ok((await tools.invoke(call)).isError)
  visible = new Map([...visible, [name, { name }], ['hidden', { name: 'hidden' }]])
  assert.deepEqual((await tools.refresh()).map(t => t.name), [name])
  assert.equal((await tools.invoke(call)).text, 'ok')
  visible.delete(name)
  assert.ok((await tools.invoke(call)).isError)
  assert.equal(dispatched, 1)
  tools.dispose()
})

test('Web never resolves local credentials for gateway, automation or opaque model blocks', async () => {
  const compat = { chatTemplateArgs: {}, chatTemplateKwargs: {} }
  const profile = { api: 'openai-completions', apiKeyEnv: 'FIXTURE', baseURL: 'https://example.invalid/',
    headers: {}, compat, models: [{ id: 'mock', compat, contextWindow: 16384, maxTokens: 1024 }] }
  const service = { options: {}, nativeProfile: () => profile }
  let reads = 0
  const ctx = { heronAiAcp: service, get: name => name === 'credentials'
    ? { resolve: () => { reads++; return { value: 'fixture' } } } : undefined }
  const route = (messages = []) => webModel(ctx, { provider: 'sample', model: 'mock', messages }, {}, [])
  service.modelGateway = {}
  assert.equal((await route()).key, undefined)
  delete service.modelGateway
  service.options.automation = true
  assert.equal((await route()).key, undefined)
  service.options.automation = false
  assert.equal((await route([{ role: 'user', content: [{ type: 'image' }] }])).key, undefined)
  assert.equal((await route([{ role: 'assistant', content: [], source: { replayState: {} } }])).key, undefined)
  assert.equal(reads, 0)
  assert.equal((await route()).endpoint, profile.baseURL)
  assert.equal(reads, 1)
})
