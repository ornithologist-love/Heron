// Anchor: Docs/architecture/extensions.md#本机-agent
import assert from 'node:assert/strict'
import test from 'node:test'
import { AppServer } from '../codex/app-server.mjs'
import { apply as applyCodex } from '../codex/index.mjs'

let userId = 0
const user = text => ({ id: 'mock-user-' + (++userId), role: 'user', source: { kind: 'user' }, content: [{ type: 'text', text }] })

function codexFixture(t, { race = false, failSteer = false, fast = false, reportUsage = false, system } = {}) {
  const calls = [], listeners = new Map(), activities = [], states = new Map()
  const agent = { session: { id: 'mock-session' }, inbox: { nextStep: [] } }
  let notify, receiveRequest, driver, disconnect, turn = 0, cwd = '/mock-workspace'
  const replies = new Map(), interactions = []
  const complete = () => {
    if (reportUsage) notify('thread/tokenUsage/updated', { threadId: 'mock-thread', tokenUsage: {
      last: { inputTokens: 5, cachedInputTokens: 1, outputTokens: 2, totalTokens: 7 },
    } })
    notify('turn/completed', { threadId: 'mock-thread', turn: { id: String(turn), status: 'completed' } })
  }
  t.mock.method(AppServer, 'create', async ({ onNotification, onRequest, onClose }) => {
    disconnect = onClose
    notify = onNotification
    receiveRequest = onRequest
    return { initialize() {}, reply(id, value) { replies.get(id)(value) }, unsupported(id) { replies.get(id)({ unsupported: true }) },
      reject(id, message) { replies.get(id)({ error: message }) }, async request(method, params) {
      calls.push({ method, params })
      switch (method) {
        case 'account/read': return { account: { type: 'chatgpt' } }
        case 'model/list': return { data: [{ model: 'mock-model', serviceTiers: [{ id: 'fast' }] }] }
        case 'thread/resume': return {}
        case 'thread/start': return { thread: { id: 'mock-thread' } }
        case 'turn/start':
          turn++
          notify('item/agentMessage/delta', { threadId: 'mock-thread', turnId: String(turn), itemId: 'item-' + turn, delta: 'Mock reply' })
          if (turn > 1) complete()
          return { turn: { id: String(turn) } }
        case 'turn/steer':
          if (failSteer) throw Error('Codex request timed out')
          if (race) { complete(); throw Error('no active turn to steer') }
          complete()
          return { turnId: String(turn) }
        case 'turn/interrupt': return {}
        default: assert.fail('Unexpected request ' + method)
      }
    } }
  })
  applyCodex({ on: (name, handler) => listeners.set(name, handler), inject() {}, effect: effect => effect(), provide() {},
    webServer: { register() {} }, connection: {},
    llm: { registerAgentCatalog() {} }, agents: { registerProtocol: (_provider, value) => { driver = value } },
    agentSessionOptions: { snapshot: async () => ({ serviceTier: fast }), state: async session => states.get(session), checkpoint: async (session, _provider, state) => { states.set(session, state) } },
    approval: { request: async value => { interactions.push(value); return 'allowed-once' } },
    get: key => key === 'userQuestions' ? { ask: async value => { interactions.push(value); return { answers: [{ id: 'mock-question', selected: ['Choice'], custom: 'Custom' }] } } } : undefined,
    workingDirectory: { get: () => cwd }, sandboxPolicy: { resolve: () => ({ mode: 'read-only' }) },
  })
  const options = { model: 'mock-model', sessionId: agent.session.id }
  const first = user('mock initial input'), next = user('mock added input')
  // The loop-built request leads with the system prompt that carries the Agent's persona.
  const history = system === undefined ? [first]
    : [{ id: 'mock-system', role: 'system', source: { kind: 'system-prompt' }, content: [{ type: 'text', text: system }] }, first]
  return { calls, agent, complete, next, interactions, activities, states,
    notify: (method, params) => notify(method, { threadId: 'mock-thread', turnId: String(turn), ...params }),
    setCwd: value => { cwd = value },
    disconnect: () => disconnect(Error('isolated disconnect')),
    modelOptions: () => driver.sessionOptions('mock-model'),
    requestServer: (method, params) => new Promise(resolve => {
      const id = 'mock-request-' + replies.size
      replies.set(id, resolve)
      receiveRequest({ id, method, params })
    }),
    start: signal => driver.run({ agent, reportActivity: value => activities.push(value), request: { ...options, signal, messages: history }, admitSteering: async () => {
      const messages = agent.inbox.nextStep
      agent.inbox.nextStep = []
      return messages
    } }),
    insert: () => listeners.get('agent/inbox/inserted')({ agent, message: next }),
    continue: segment => driver.run({ agent, reportActivity: value => activities.push(value), admitSteering: async () => [], request: { ...options, messages: [...history,
      { role: 'assistant', content: [], source: { provider: 'codex-native', replayState: segment.at(-1).replayState } }, next] } }),
  }
}

for (const race of [false, true]) test(`steering is admitted once ${race ? 'after completion races' : 'into the active turn'}`, { timeout: 2000 }, async t => {
  const f = codexFixture(t, { race }), stream = f.start()
  assert.equal((await stream.next()).value.type, 'block-start')
  f.agent.inbox.nextStep = [f.next]
  f.insert()
  await Array.fromAsync(stream)
  const steering = f.calls.filter(c => c.method === 'turn/steer')
  assert.equal(steering.length, 1)
  assert.equal(steering[0].params.expectedTurnId, '1')
  assert.deepEqual(steering[0].params.input.map(b => b.text), ['mock added input'])
  assert.equal(f.calls.filter(c => c.method === 'turn/start').length, race ? 2 : 1)
})

test('queued followup waits for completion and reuses the thread without replaying old input', { timeout: 2000 }, async t => {
  const f = codexFixture(t), stream = f.start()
  await stream.next()
  f.insert() // Queued for next turn, so absent from nextStep.
  f.complete()
  const segment = await Array.fromAsync(stream)
  await Array.fromAsync(f.continue(segment))
  assert.equal(f.calls.filter(c => c.method === 'turn/steer').length, 0)
  assert.equal(f.calls.filter(c => c.method === 'thread/start').length, 1)
  const starts = f.calls.filter(c => c.method === 'turn/start')
  assert.equal(starts.length, 2)
  assert.deepEqual(starts[1].params.input.map(b => b.text), ['mock added input'])
})

test('an uncertain steering receipt fails without resending the input', { timeout: 2000 }, async t => {
  const f = codexFixture(t, { failSteer: true }), stream = f.start()
  await stream.next()
  f.agent.inbox.nextStep = [f.next]
  f.insert()
  await assert.rejects(Array.fromAsync(stream), /timed out/)
  assert.equal(f.calls.filter(c => c.method === 'turn/start').length, 1)
  assert.equal(f.calls.filter(c => c.method === 'turn/steer').length, 1)
})

test('declared Fast maps to the App Server service tier', async t => {
  const f = codexFixture(t, { fast: true }), stream = f.start()
  await stream.next()
  assert.equal((await f.modelOptions())[0].kind, 'toggle')
  assert.equal(f.calls.find(call => call.method === 'turn/start').params.serviceTier, 'fast')
  f.complete()
  await Array.fromAsync(stream)
})

test('canceling a live protocol turn interrupts its exact remote turn once', async t => {
  const f = codexFixture(t), controller = new AbortController(), stream = f.start(controller.signal)
  await stream.next()
  controller.abort(Error('mock cancellation'))
  await assert.rejects(Array.fromAsync(stream), /mock cancellation/)
  const interrupts = f.calls.filter(call => call.method === 'turn/interrupt')
  assert.equal(interrupts.length, 1)
  assert.deepEqual(interrupts[0].params, { threadId: 'mock-thread', turnId: '1' })
})

test('approvals and questions use the live Agent and reject requests for another thread', async t => {
  const f = codexFixture(t), stream = f.start()
  await stream.next()
  assert.deepEqual(await f.requestServer('item/commandExecution/requestApproval', { threadId: 'other-thread', turnId: '1' }), { unsupported: true })
  assert.deepEqual(await f.requestServer('item/commandExecution/requestApproval', { threadId: 'mock-thread', turnId: '1', command: 'fixture-command' }), { decision: 'accept' })
  assert.deepEqual(await f.requestServer('item/tool/requestUserInput', { threadId: 'mock-thread', turnId: '1', questions: [{ id: 'mock-question', question: 'Fixture?' }] }),
    { answers: { 'mock-question': { answers: ['Choice', 'Custom'] } } })
  assert.equal(f.interactions.length, 2)
  for (const request of f.interactions) assert.equal(request.agent, f.agent)
  f.complete()
  await Array.fromAsync(stream)
})

test('a completion race retains usage from both remote turns', async t => {
  const f = codexFixture(t, { race: true, reportUsage: true }), stream = f.start()
  await stream.next()
  f.agent.inbox.nextStep = [f.next]
  f.insert()
  const records = await Array.fromAsync(stream)
  assert.deepEqual(records.find(record => record.type === 'usage').usage,
    { inputTokens: 8, cacheReadTokens: 2, outputTokens: 4, totalTokens: 14 })
})



test('execution activity survives approvals and completion without becoming assistant text', async t => {
  const f = codexFixture(t), stream = f.start()
  await stream.next()
  f.notify('item/started', { item: { id: 'isolated-command', type: 'commandExecution', command: 'fixture command', status: 'inProgress' } })
  f.notify('item/commandExecution/outputDelta', { itemId: 'isolated-command', delta: 'fixture output' })
  await f.requestServer('item/commandExecution/requestApproval', { threadId: 'mock-thread', turnId: '1', itemId: 'isolated-command', command: 'fixture command' })
  f.notify('item/completed', { item: { id: 'isolated-command', type: 'commandExecution', command: 'fixture command', status: 'completed', exitCode: 0, aggregatedOutput: 'fixture output' } })
  f.notify('item/completed', { item: { id: 'isolated-mcp', type: 'mcpToolCall', server: 'fixture', tool: 'isolated', status: 'failed', error: { message: 'fixture failure' } } })
  f.complete()
  const chunks = await Array.fromAsync(stream)
  assert.ok(f.activities.some(value => value.status === 'waiting'))
  assert.ok(f.activities.some(value => value.detailDelta === 'fixture output'))
  assert.ok(f.activities.some(value => value.kind === 'command' && value.status === 'completed'))
  assert.ok(f.activities.some(value => value.kind === 'mcp' && value.status === 'failed'))
  assert.ok(!chunks.some(value => value.text?.includes('fixture output')))
})

test('disconnect retains the original thread and resumes without replaying its admitted input', async t => {
  const f = codexFixture(t), stream = f.start()
  await stream.next()
  f.notify('item/started', { item: { id: 'isolated-command', type: 'commandExecution', command: 'fixture command' } })
  // Let the pending item reach the protocol before the process closes.
  const continuation = stream.next()
  f.disconnect()
  await assert.rejects(async () => { await continuation; await Array.fromAsync(stream) }, /连接已断开/)
  assert.equal(f.states.get(f.agent.session.id).threadId, 'mock-thread')
  const resumed = f.continue([{ replayState: { response: { sessionId: f.agent.session.id, cwd: '/mock-workspace', threadId: 'mock-thread' } } }])
  await Array.fromAsync(resumed)
  assert.equal(f.calls.filter(value => value.method === 'thread/start').length, 1)
  assert.equal(f.calls.filter(value => value.method === 'thread/resume').length, 1)
  assert.deepEqual(f.calls.filter(value => value.method === 'turn/start').at(-1).params.input.map(value => value.text), ['mock added input'])
})


test('a changed working directory starts a new thread with an explicit connection activity', async t => {
  const f = codexFixture(t), stream = f.start()
  await stream.next(); f.complete()
  const segment = await Array.fromAsync(stream)
  f.setCwd('/isolated-other-workspace')
  await Array.fromAsync(f.continue(segment))
  const starts = f.calls.filter(value => value.method === 'thread/start')
  assert.equal(starts.length, 2)
  assert.equal(starts.at(-1).params.cwd, '/isolated-other-workspace')
  assert.ok(f.activities.some(value => value.kind === 'connection' && value.id === 'cwd-change'))
})

test('the leading system prompt becomes the Codex thread developer instructions', async t => {
  const f = codexFixture(t, { system: 'You are a read-only reviewer.' }), stream = f.start()
  await stream.next(); f.complete()
  await Array.fromAsync(stream)
  const start = f.calls.find(value => value.method === 'thread/start')
  assert.equal(start.params.developerInstructions, 'You are a read-only reviewer.')
  // The persona never leaks into conversation input; Codex owns its own loop.
  assert.deepEqual(f.calls.find(value => value.method === 'turn/start').params.input.map(value => value.text), ['mock initial input'])
})

test('a resumed thread re-sends the current developer instructions', async t => {
  const f = codexFixture(t, { system: 'You are a read-only reviewer.' }), stream = f.start()
  await stream.next()
  f.notify('item/started', { item: { id: 'isolated-command', type: 'commandExecution', command: 'fixture command' } })
  const continuation = stream.next()
  f.disconnect()
  await assert.rejects(async () => { await continuation; await Array.fromAsync(stream) }, /连接已断开/)
  // A resumed thread keeps its original instructions, so the resume call carries them again.
  await Array.fromAsync(f.continue([{ replayState: { response: { sessionId: f.agent.session.id, cwd: '/mock-workspace', threadId: 'mock-thread' } } }]))
  const resume = f.calls.filter(value => value.method === 'thread/resume')
  assert.equal(resume.length, 1)
  assert.equal(resume[0].params.developerInstructions, 'You are a read-only reviewer.')
})
