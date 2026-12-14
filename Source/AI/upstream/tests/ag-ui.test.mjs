// Anchor: upstream/ag-ui/README.md
import assert from 'node:assert/strict'
import test from 'node:test'
import { readSse } from '../ag-ui/sse.mjs'
import { runAgui } from '../ag-ui/protocol.mjs'
import { apply } from '../ag-ui/index.mjs'

const encoder = new TextEncoder()
const response = events => new Response(events.map(event => `data: ${JSON.stringify(event)}\r\n\r\n`).join('') + 'data: [DONE]\n\n', { headers: { 'Content-Type': 'text/event-stream' } })
const input = { model: 'fixture-model', cwd: '/isolated/work', messages: [{ id: 'fixture-input', role: 'user', content: [{ type: 'text', text: 'fixture question' }] }] }
const provider = { id: 'fixture-provider', endpoint: 'https://agent.example.org/run' }

test('SSE decoding preserves split unicode, CRLF, multiline data and final unterminated frames', async () => {
  const bytes = encoder.encode(': heartbeat\r\nevent: sample\r\ndata: first\r\ndata: 第二行\r\n\r\ndata: tail')
  const stream = new ReadableStream({ start(controller) { for (const byte of bytes) controller.enqueue(new Uint8Array([byte])); controller.close() } })
  assert.deepEqual(await Array.fromAsync(readSse(stream)), [{ event: 'sample', data: 'first\n第二行' }, { event: '', data: 'tail' }])
})

test('standard text, chunk, reasoning, tools and step usage share the external Agent stream', async () => {
  const activities = [], events = [
    { type: 'RUN_STARTED', threadId: 'fixture-thread' },
    { type: 'TEXT_MESSAGE_START', messageId: 'first' }, { type: 'TEXT_MESSAGE_CONTENT', messageId: 'first', delta: 'A' }, { type: 'TEXT_MESSAGE_END', messageId: 'first' },
    { type: 'TEXT_MESSAGE_CHUNK', messageId: 'second', delta: 'B' },
    { type: 'THINKING_TEXT_MESSAGE_CONTENT', messageId: 'thought', delta: 'C' },
    { type: 'REASONING_MESSAGE_CHUNK', messageId: 'reason', delta: 'D' },
    { type: 'TOOL_CALL_START', toolCallId: 'call', toolCallName: 'fixture-tool' },
    { type: 'TOOL_CALL_ARGS', toolCallId: 'call', delta: '{"fixture":true}' }, { type: 'TOOL_CALL_END', toolCallId: 'call' },
    { type: 'TOOL_CALL_RESULT', toolCallId: 'call', content: 'fixture result' },
    { type: 'STEP_STARTED', stepName: 'first', token_usage: { input_tokens: 11 } },
    { type: 'STEP_FINISHED', stepName: 'first', token_usage: { input_tokens: 11, output_tokens: 7, total_tokens: 18 } }, { type: 'RUN_FINISHED' },
  ]
  const chunks = await Array.fromAsync(runAgui(provider, { ...input, reportActivity: value => activities.push(value) }, { fetch: async () => response(events) }))
  assert.deepEqual(chunks.filter(chunk => chunk.type.endsWith('-delta')).map(chunk => chunk.text), ['A', 'B', 'C', 'D'])
  assert.equal(new Set(chunks.filter(chunk => chunk.type.endsWith('-delta')).map(chunk => chunk.index)).size, 4)
  assert.equal(activities[0].status, 'running'); assert.equal(activities.at(-1).detail, 'fixture result')
  assert.equal(activities.at(-1).status, 'completed')
  assert.equal(chunks.filter(chunk => chunk.type === 'usage').at(-1).usage.totalTokens, 18)
  assert.equal(chunks.at(-1).type, 'finish')
})

test('run errors remain structured, never become assistant text, and fail open activities', async () => {
  const activities = [], chunks = []
  await assert.rejects(async () => {
    for await (const chunk of runAgui(provider, { ...input, reportActivity: value => activities.push(value) }, { fetch: async () => response([
      { type: 'TOOL_CALL_START', toolCallId: 'pending' }, { type: 'RUN_ERROR', code: 'FIXTURE_FAILURE', message: 'fixture refusal' },
    ]) })) chunks.push(chunk)
  }, error => error.code === 'FIXTURE_FAILURE' && error.message === 'fixture refusal')
  assert.equal(chunks.length, 0); assert.equal(activities.at(-1).status, 'failed')
  await assert.rejects(Array.fromAsync(runAgui(provider, input, { fetch: async () => new Response('data: {"type":"TEXT_MESSAGE_CHUNK","delta":"partial"}\n\n', { headers: { 'Content-Type': 'text/event-stream' } }) })), { code: 'AGUI_STREAM_INTERRUPTED' })
})

test('continuation checkpoints survive a new client and reset across directory bindings without storing credentials', async () => {
  let saved, calls = 0
  const credentials = { resolve: async () => ({ value: 'fixture-secret-' + ++calls }) }
  const fetcher = async (_url, request) => {
    const body = JSON.parse(request.body)
    assert.equal(request.headers.get('Authorization'), 'Bearer fixture-secret-' + calls)
    if (calls === 2) assert.equal(body.threadId, 'fixture-remote')
    return response([{ type: 'RUN_STARTED', threadId: 'fixture-remote' }, { type: 'RUN_FINISHED' }])
  }
  const definition = { ...provider, credential: 'FIXTURE_TOKEN' }
  await Array.fromAsync(runAgui(definition, { ...input, checkpoint: state => { saved = state } }, { credentials, fetch: fetcher }))
  assert.equal(saved.pending, false)
  assert.ok(!JSON.stringify(saved).includes('fixture-secret'))
  await Array.fromAsync(runAgui(definition, { ...input, continuation: saved, checkpoint: state => { saved = state } }, { credentials, fetch: fetcher }))
  await Array.fromAsync(runAgui(definition, { ...input, cwd: '/another/work', continuation: saved }, { credentials, fetch: async (_url, request) => {
    assert.notEqual(JSON.parse(request.body).threadId, 'fixture-remote'); return response([{ type: 'RUN_FINISHED' }])
  } }))
})

test('aborting a run cancels its blocked reader and never reports a successful finish', async () => {
  const controller = new AbortController()
  let cancelled = false
  const stream = new ReadableStream({ start(sink) { sink.enqueue(encoder.encode('data: {"type":"TEXT_MESSAGE_CHUNK","delta":"fixture"}\n\n')) }, cancel() { cancelled = true } })
  const run = runAgui(provider, { ...input, signal: controller.signal }, { fetch: async () => new Response(stream, { headers: { 'Content-Type': 'text/event-stream' } }) })
  assert.equal((await run.next()).value.text, 'fixture')
  const blocked = run.next()
  controller.abort(new DOMException('fixture cancelled', 'AbortError'))
  await assert.rejects(blocked, { name: 'AbortError' })
  assert.equal(cancelled, true)
})

test('standalone configuration registers only Agent catalogs, protocols and shared session controls', async () => {
  let service, driver, catalog
  const context = { credentials: {}, workingDirectory: {}, inject() {}, on() {}, provide(_name, value) { service = value }, effect: setup => setup(), emit() {},
    llm: { registerAgentCatalog(_ids, value) { catalog = value; return () => {} } },
    agents: { registerProtocol(_id, value) { driver = value; return () => {} } },
    agentSessionOptions: { register: () => () => {} },
  }
  apply(context, { providers: { 'fixture-configured': { endpoint: 'https://agent.example.org/run', models: [{ id: 'fixture-model', name: 'Fixture' }] } } })
  assert.equal(driver.protocol, 'ag-ui'); assert.equal(driver.supportsSteering, false)
  assert.equal((await catalog.listModels())[0].provider, 'fixture-configured')
  assert.deepEqual((await service.models('fixture-configured'))[0].inputModalities, ['text'])
})

test('native driver saves continuation through the shared session service and reads it on the next run', async () => {
  let service, driver, saved
  const previousFetch = globalThis.fetch, bodies = []
  globalThis.fetch = async (_url, request) => {
    bodies.push(JSON.parse(request.body))
    return response([{ type: 'RUN_STARTED', threadId: 'fixture-retained' }, { type: 'RUN_FINISHED' }])
  }
  try {
    apply({ credentials: {}, workingDirectory: { get: () => input.cwd }, inject() {}, on() {}, provide(_name, value) { service = value }, effect: setup => setup(), emit() {},
      llm: { registerAgentCatalog: () => () => {} }, agents: { registerProtocol(_id, value) { driver = value; return () => {} } },
      agentSessionOptions: { register: () => () => {}, snapshot: async () => ({ mode: 'fixture-choice' }), state: async () => saved,
        checkpoint: async (_session, _provider, value) => { saved = value } },
    }, { providers: { 'fixture-native': { endpoint: provider.endpoint, models: [{ id: input.model, name: 'Fixture' }] } } })
    assert.ok(service)
    const turn = { agent: { session: { id: 'fixture-session' } }, request: input, reportActivity() {} }
    await Array.fromAsync(driver.run(turn)); await Array.fromAsync(driver.run(turn))
    assert.equal(saved.pending, false); assert.equal(bodies[1].threadId, 'fixture-retained')
    assert.equal(bodies[0].forwardedProps.mode, 'fixture-choice')
  } finally { globalThis.fetch = previousFetch }
})
