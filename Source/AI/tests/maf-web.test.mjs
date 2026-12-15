// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdir, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { fileURLToPath } from 'node:url'

const dll = process.env.HERON_TEST_RUNTIME_DLL || fileURLToPath(new URL('../dist/app/AiHost/maf/Heron.AI.MAF.dll', import.meta.url))

const webOptions = { skip: !existsSync(dll) && 'requires npm run build', timeout: 35000 }

async function webFixture(t, decide, { mcp, env, desktop = false, orchestrate = true } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'maf-browser-'))
  const workspace = path.join(dir, 'workspace')
  await mkdir(workspace)
  const seen = []
  if (mcp) {
    const file = path.join(dir, 'fruit-mcp.json')
    await writeFile(file, JSON.stringify({ mcpServers: { fruit: { url: mcp, failOnStartupError: true } } }))
    env = { HERON_MAF_MCP_CONFIG: file }
  }
  const model = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    const step = seen.push(JSON.parse(raw))
    const reply = await decide(seen[step - 1], step)
    const call = Array.isArray(reply) && reply
    const delta = call ? { tool_calls: [{ index: 0, id: call[2] ?? 'call-' + step, type: 'function',
      function: { name: call[0], arguments: JSON.stringify(call[1]) } }] } : { content: reply ?? 'plum' }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const emit = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({ id: 'sample', created: 1, model: 'sample',
      object: 'chat.completion.chunk', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n')
    // Both empty and null finish reasons denote an unfinished stream.
    emit({ role: 'assistant' }, ''); emit(delta); emit({}, call ? 'tool_calls' : 'stop'); res.end('data: [DONE]\n\n')
  })
  model.listen(0, '127.0.0.1')
  await once(model, 'listening')
  const shellToken = crypto.randomUUID().replaceAll("-", "")
  const requests = []
  let scheduled
  let child, closed
  async function shutdown() {
    child?.stdin.end()
    if (closed) await closed
  }
  t.after(async () => {
    await shutdown()
    model.closeAllConnections()
    model.close()
    await rm(dir, { recursive: true, force: true })
  })
  const launch = async () => {
    child = spawn('dotnet', [dll, '--web', '--state-dir', dir, '--workspace', workspace, ...(desktop ? ['--token', shellToken] : [])], {
      windowsHide: true, signal: t.signal, env: { ...Object.fromEntries(Object.entries(process.env)
        .filter(([k]) => !/HERON_|PROXY|TOKEN|API_KEY/i.test(k))), HOME: dir, USERPROFILE: dir, LOCALAPPDATA: dir, ...(desktop && { HERON_DESKTOP_AUTOMATION: "1" }), ...env }
    })
    closed = once(child, 'close')
    const output = createInterface({ input: child.stdout })
    const [line] = await once(output, 'line')
    if (desktop) output.on('line', line => {
      const frame = JSON.parse(line)
      if (frame.kind !== 'desktopAutomation') return
      requests.push(frame.data)
      child.stdin.write(JSON.stringify({ id: frame.id, result: { enabled: false }, done: true }) + '\n')
    })
    const ready = JSON.parse(line)
    assert.equal(ready.runtime, 'maf')
    assert.equal(ready.pid, child.pid)
    const url = new URL(ready.url)
    const headers = { authorization: 'Bearer ' + url.searchParams.get('auth'), 'content-type': 'application/json' }
    assert.equal((await fetch(url.origin + '/api/bootstrap')).status, 401)
    scheduled = (body, trusted = true) => fetch(url.origin + '/heron-ai-host/scheduled-turn', {
      method: 'POST', headers: trusted ? { ...headers, authorization: 'Bearer ' + shellToken } : headers,
      body: JSON.stringify(body), signal: t.signal
    })
    return (route, body) => fetch(url.origin + '/api/' + route, {
      method: body ? 'POST' : 'GET', headers, body: JSON.stringify(body), signal: t.signal
    })
  }
  let call = await launch()
  const { id: key } = await (await call('models', { provider: 'fixture', model: 'sample', api: 'openai-completions',
    endpoint: 'http://127.0.0.1:' + model.address().port + '/v1' })).json()
  const { id } = await (await call('chats', { model: key, workspace: 'default', readOnly: false, orchestrate })).json()
  const chat = 'chats/' + id
  async function until(condition, route = chat) {
    const events = await call(route + '/events')
    let buffer = ''
    for await (const chunk of events.body.pipeThrough(new TextDecoderStream())) {
      const parts = (buffer + chunk).split('\n\n')
      buffer = parts.pop()
      for (const data of parts) {
        const state = JSON.parse(data.slice(6))
        if (condition(state)) return state
        assert.notEqual(state.rounds.at(-1)?.status, 'failed')
      }
    }
    assert.fail('stream closed early')
  }
  async function restart() {
    await shutdown()
    call = await launch()
  }
  return { requests, scheduled: (...args) => scheduled(...args), call: (...args) => call(...args), chat, workspace, until, restart, seen,
    endpoint: 'http://127.0.0.1:' + model.address().port + '/v1' }
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('scheduled turns wait for foreground approval and never join its queue', webOptions, async t => {
  const { call, until, requests, scheduled, chat } = await webFixture(t, (_, step) => step === 1
    ? ['create_schedule', { name: 'fruit', prompt: 'pear', mode: 'existing', frequency: 'interval', minutes: 30 }]
    : 'plum', { desktop: true })
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'fruit' })).status, 202)
  const state = await until(s => s.pending || !s.chat.active)
  assert.ok(state.pending)
  assert.deepEqual(requests, [])
  const input = { taskID: 'fruit', runID: 'two', sessionID: state.chat.id, permission: 'read-only', text: 'peach' }
  const conflict = await scheduled(input)
  assert.equal(conflict.status, 409)
  assert.equal((await conflict.json()).busy, true)
  assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge: state.pending.id, allow: true })).status, 204)
  assert.equal((await until(s => !s.chat.active)).rounds.length, 1)
  assert.equal(requests.length, 1)
  assert.equal(requests[0].action, 'schedule')
  assert.equal(requests[0].sessionID, state.chat.id)
  assert.equal((await scheduled(input)).status, 200)
  const done = await until(s => !s.chat.active)
  assert.equal(done.from + done.rounds.length, 2)
  assert.equal(done.rounds.at(-1).schedule.runID, 'two')
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('scheduled turns isolate authority, preserve history and deduplicate after restart', webOptions, async t => {
  const { requests, scheduled, chat, call, restart, until, seen } = await webFixture(t, (_, step) => step === 2 ? ['cancel_schedule', {}] : 'pear', { desktop: true })
  const first = (await until(() => true)).chat
  const input = { taskID: 'fruit', runID: 'one', sessionID: first.id, permission: 'read-only', text: 'melon' }
  assert.equal((await scheduled(input, false)).status, 401)
  const submit = async body => {
    const res = await scheduled(body)
    assert.equal(res.status, 200)
    return res.json()
  }
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'apple' })).status, 202)
  await until(s => !s.chat.active)
  const result = await submit(input)
  assert.equal(result.sessionID, first.id)
  const done = await until(s => s.pending || !s.chat.active)
  assert.ok(!done.pending)
  assert.deepEqual(requests, [{ action: 'stopSelf', taskID: 'fruit', runID: 'one' }])
  assert.equal(done.chat.permission, first.permission)
  assert.equal(done.rounds.at(-1).schedule.taskID, 'fruit')
  assert.match(JSON.stringify(seen.at(-1).messages), /apple.*pear.*melon/)
  const tools = seen.at(-1).tools.map(x => x.function.name)
  assert.ok(tools.includes('cancel_schedule'))
  for (const tool of ['create_schedule', 'update_schedule', 'run_automation', 'run_shell', 'file_access_write'])
    assert.ok(!tools.includes(tool), tool)
  await restart()
  assert.deepEqual(await submit(input), result)
  assert.equal((await until(() => true)).rounds.length, 2)
  const other = await submit({ ...input, runID: 'two', sessionID: null, model: first.model, workspace: 'default' })
  assert.notEqual(other.sessionID, first.id)
  const fresh = await until(s => !s.chat.active, 'chats/' + other.sessionID)
  assert.equal(fresh.chat.createdByTaskID, 'fruit')
  assert.equal(fresh.rounds.length, 1)
  assert.doesNotMatch(JSON.stringify(seen.at(-1).messages), /apple/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('fork preserves an exact turn prefix across restart and continues independently', webOptions, async t => {
  const { call, chat, until, restart, seen } = await webFixture(t, (_, step) => ['pear', 'berry', 'kiwi'][step - 1])
  const send = async (route, text) => {
    assert.equal((await call(route + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    return until(s => !s.chat.active, route)
  }
  assert.equal((await (await call(chat + '/fork', {})).json()).unavailable, true)
  await send(chat, 'apple')
  await send(chat, 'orange')
  const fork = async body => {
    const child = await (await call(chat + '/fork', body)).json()
    assert.ok(child.id && !child.parentSessionId && !child.blank && !child.active)
    return 'chats/' + child.id
  }
  const all = await fork({})
  const branch = await fork({ turns: 1 })
  await restart()
  assert.equal((await until(() => true, all)).rounds.length, 2)
  const continued = await send(branch, 'melon')
  assert.equal(continued.from + continued.rounds.length, 2)
  const messages = JSON.stringify(seen.at(-1).messages)
  assert.match(messages, /apple.*pear.*melon/)
  assert.doesNotMatch(messages, /orange|berry/)
  assert.equal((await until(() => true)).rounds.length, 2)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('draft mode controls the actual delegation tools independently of permissions', webOptions, async t => {
  const { chat, call, restart, seen, until } = await webFixture(t, () => 'plum', { orchestrate: false })
  const change = orchestrate => call(chat + '/configuration', { orchestrate })
  const draft = (await until(() => true)).chat
  assert.equal(draft.orchestrate, false)
  const selected = await (await change(true)).json()
  assert.equal(selected.permission, draft.permission)
  assert.equal(selected.model, draft.model)
  await restart()
  assert.equal((await until(() => true)).chat.orchestrate, true)
  const solo = await (await call('chats', { model: draft.model, workspace: 'default', readOnly: false })).json()
  assert.equal(solo.orchestrate, false)
  const names = ['Spawn', 'Wait', 'Fanout', 'GroupChat', 'Handoff']
  for (const route of [chat, 'chats/' + solo.id]) {
    assert.equal((await call(route + '/turns', { id: crypto.randomUUID(), text: 'fruit' })).status, 202)
    const done = await until(s => !s.chat.active, route)
    assert.equal(done.rounds.at(-1).status, 'completed')
    const tools = seen.at(-1).tools.map(tool => tool.function.name)
    assert.ok(tools.includes('file_access_read'))
    for (const name of names) assert.equal(tools.includes(name), route === chat, name)
  }
  assert.equal((await change(false)).status, 409)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('risk acknowledgement survives restart without granting full access', webOptions, async t => {
  const { call, chat, restart, until } = await webFixture(t, () => 'ok')
  const prefs = async () => (await call('preferences')).json()
  const namespace = 'ui-permission'
  const { revision, values } = await prefs()
  assert.notEqual(values[namespace]?.fullAccessAcknowledged, true)
  assert.equal((await call('preferences', { revision, namespace, value: { fullAccessAcknowledged: true } })).status, 200)
  await restart()
  assert.equal((await prefs()).values[namespace].fullAccessAcknowledged, true)
  assert.notEqual((await until(() => true)).chat.permission, 'danger-full-access')
  assert.equal((await call(chat + '/configuration', { permission: 'danger-full-access' })).status, 403)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('command hooks can deny a child tool without running it or losing parent events', webOptions, async t => {
  const dir = await mkdtemp(path.join(tmpdir(), 'maf-hooks-'))
  t.after(() => rm(dir, { recursive: true, force: true }))
  const config = path.join(dir, 'hooks.json')
  const events = ['SessionStart', 'UserPromptSubmit', 'PreToolUse', 'PostToolUse', 'SubagentStart', 'SubagentStop', 'Stop']
  await writeFile(config, JSON.stringify({ hooks: Object.fromEntries(events.map(event =>
    [event, [{ hooks: [{ type: 'command', command: 'node check.cjs' }] }]])) }))
  await writeFile(path.join(dir, 'check.cjs'), `
    const fs = require('node:fs')
    const { hook_event_name: event, tool_name: tool, agent_type: role } = JSON.parse(fs.readFileSync(0, 'utf8'))
    fs.appendFileSync('events', JSON.stringify([event,tool,role]) + '\\n')
    if (event === 'PreToolUse' && tool === 'file_access_read')
      console.log(JSON.stringify({hookSpecificOutput:{hookEventName:event,permissionDecision:'deny'}}))
  `)
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages, tools }, step) => {
    if (step === 1) return ['Spawn', { agent: 'researcher', task: 'inspect fruit.txt' }]
    if (messages.at(-1).role === 'user' && !tools.some(t => t.function.name === 'Spawn')) return ['file_access_read', { fileName: 'fruit.txt' }]
    return 'finished'
  }, { env: { HERON_MAF_HOOKS: config } })
  await writeFile(path.join(workspace, 'fruit.txt'), 'hidden-nectarine')
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect', permission: 'workspace-write' })).status, 202)
  const s = await until(v => !v.chat.active || v.pending)
  assert.equal(s.rounds.at(-1).status, 'completed')
  const log = (await readFile(path.join(dir, 'events'), 'utf8')).trim().split('\n').map(line => JSON.parse(line))
  assert.deepEqual(log.filter(([, tool]) => tool === 'file_access_read'), [['PreToolUse', 'file_access_read', 'researcher']])
  assert.deepEqual(log.filter(([, tool]) => tool === 'Spawn').map(([event]) => event), ['PreToolUse', 'PostToolUse'])
  assert.deepEqual(log.filter(([, tool]) => !tool).map(([event]) => event),
    ['SessionStart', 'UserPromptSubmit', 'SubagentStart', 'SubagentStop', 'Stop'])
  assert.ok(JSON.stringify(seen).includes('denied by PreToolUse'))
  assert.doesNotMatch(JSON.stringify(seen), /hidden-nectarine/)
})

test('full access survives tuning and compatible model switch, and mid-session switch keeps history', webOptions, async t => {
  const { call, chat, until, endpoint } = await webFixture(t, () => 'ok')
  const { id: model } = await (await call('models', {
    provider: 'fixture', model: 'pear', api: 'openai-completions', endpoint,
  })).json()
  assert.ok(model)
  const configure = body => call(chat + '/configuration', body)
  const grant = { permission: 'danger-full-access', confirmFullAccess: true }
  // Without explicit confirmation, full access is still denied.
  assert.equal((await configure({ permission: 'danger-full-access' })).status, 403)
  assert.equal((await configure(grant)).status, 200)
  assert.equal((await (await configure({ fast: true })).json()).permission, grant.permission)
  // Run a first turn, then switch to another compatible model and send a second turn.
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'first', permission: grant.permission })).status, 202)
  await until(s => !s.chat.active)
  const changed = await (await configure({ model })).json()
  assert.equal(changed.model, model)
  assert.equal(changed.permission, grant.permission)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'second', permission: grant.permission })).status, 202)
  await until(s => !s.chat.active)
  const after = await until(() => true)
  assert.equal(after.rounds.length, 2)
  assert.equal(after.rounds[1].status, 'completed')
})

test('Web inbox admits a steer at the next step and drains edited follow-ups once after that turn', webOptions, async t => {
  const entered = Promise.withResolvers()
  const finish = Promise.withResolvers()
  const { call, chat, until, seen } = await webFixture(t, async (_, step) => {
    if (step === 1) { entered.resolve(); await finish.promise }
    return 'reply' + step
  })
  const request = text => ({ id: crypto.randomUUID(), mode: 'queue', text })
  const post = async item => assert.equal((await call(chat + '/turns', item)).status, 202)
  const update = async (item, kind, text) => (await call(chat + '/queue/' + item.id, { kind, text })).json()
  const first = request('start')
  const steer = request('clarify')
  const queued = request('old')
  const removed = request('removed')
  const last = request('last')
  try {
    await post(first)
    await entered.promise
    for (const item of [queued, removed, steer, last]) await post(item)
    await update(queued, 'edit', 'edited')
    await update(removed, 'remove')
    await post(removed)
    await update(steer, 'steer')
    const state = await until(s => s.chat.steering?.length === 1)
    assert.deepEqual(state.chat.queued.map(m => m.text), ['edited', 'last'])
    assert.equal(state.chat.steering[0].id, steer.id)
    assert.equal((await update(steer, 'steer')).errorCode, 'session/queue-item-not-found')
  } finally { finish.resolve() }
  await until(s => !s.chat.active)
  const { rounds } = await until(() => true)
  assert.deepEqual(rounds.map(r => r.items.filter(i => i.role === 'user').map(i => i.id)),
    [[first.id, steer.id], [queued.id, last.id]])
  const prompts = [first.text, steer.text, queued.text, 'edited', last.text, removed.text]
  const inputs = body => body.messages.filter(m => m.role === 'user' && prompts.includes(m.content)).map(m => m.content)
  assert.deepEqual(seen.map(inputs), [['start'], ['start', 'clarify'], ['start', 'clarify', 'edited', 'last']])
  const late = { requestId: crypto.randomUUID(), target: 'main', text: 'late', permission: 'workspace-write', queueIfClosed: true }
  const steerAt = id => call(chat + '/turns/' + id + '/steer', late)
  assert.equal((await steerAt(first.id)).status, 409)
  assert.equal((await steerAt(queued.id)).status, 204)
  await until(s => !s.chat.active)
  assert.equal((await steerAt(queued.id)).status, 204)
  assert.equal(seen.length, 4)
  assert.equal(seen.at(-1).messages.filter(m => m.content === 'late').length, 1)
})

test('stopping and reopening a local Web turn retains pending work without dispatch or permission escalation', webOptions, async t => {
  const { call, chat, until, restart, seen } = await webFixture(t, (_, step) =>
    step === 1 ? ['file_access_write', { fileName: 'mock.txt', content: 'fruit' }] : 'ok')
  const first = { id: crypto.randomUUID(), text: 'one' }
  const next = { id: crypto.randomUUID(), mode: 'queue', text: 'two' }
  await call(chat + '/turns', first)
  await until(s => s.pending)
  assert.equal((await call(chat + '/turns', next)).status, 202)
  const live = { target: 'main', text: 'earlier', requestId: crypto.randomUUID() }
  assert.equal((await call(chat + '/turns/' + first.id + '/steer', live)).status, 204)
  await call(chat + '/turns/' + first.id + '/cancel', {})
  await until(s => !s.chat.active)
  await restart()
  const state = await until(() => true)
  assert.deepEqual(state.chat.queued.map(item => item.id), [live.requestId, next.id])
  assert.equal(seen.length, 1)
  await call(chat + '/configuration', { permission: 'danger-full-access', confirmFullAccess: true })
  const resume = { id: crypto.randomUUID(), text: 'resume', permission: 'danger-full-access' }
  assert.equal((await call(chat + '/turns', resume)).status, 409)
  assert.equal(seen.length, 1)
})

test('managed Web binds authority and approval to one host and turn, preserving only committed model context across restart', webOptions, async t => {
  const { call, chat, workspace, until, restart, seen } = await webFixture(t, (_, step) =>
    step === 1 ? ['file_access_write', { fileName: 'mock.txt', content: 'pear' }]
      : step === 3 ? ['Handoff', { agent: 'reviewer', task: 'check fruit' }] : step === 4 ? 'apricot' : 'plum')
  const prompt = { id: crypto.randomUUID(), text: 'orchard' }
  assert.equal((await call(chat + '/turns', prompt)).status, 202)
  const { pending } = await until(state => state.pending)
  const route = chat + '/turns/' + prompt.id + '/approve'
  assert.equal((await call(route, { challenge: 'unrelated', allow: true })).status, 409)
  assert.equal((await call(route, { challenge: pending.id, allow: false })).status, 204)
  await until(s => !s.chat.active)
  assert.equal((await call(route, { challenge: pending.id, allow: true })).status, 409)
  assert.equal(existsSync(path.join(workspace, 'mock.txt')), false)
  await restart()
  assert.equal((await call(chat + '/turns', prompt)).status, 202)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'next' })).status, 202)
  await until(s => !s.chat.active && s.rounds.at(-1)?.status === 'completed')
  assert.equal(seen.length, 4)
  assert.match(JSON.stringify(seen[2].messages), /orchard/)
  await restart()
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'continue' })).status, 202)
  await until(s => !s.chat.active)
  const { messages } = seen.at(-1)
  assert.match(JSON.stringify(messages[0]), /You are reviewer\./)
  assert.equal(messages.filter(m => m.role === 'tool' && m.tool_call_id === 'call-3').length, 1)
  assert.ok(messages.some(m => m.role === 'assistant' && m.content === 'apricot'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('full access never grants read-only workers write or shell, including after handoff', webOptions, async t => {
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Fanout', { agents: ['researcher', 'reviewer'], task: 'inspect fruit.txt' }]
    if (messages.at(-1).role === 'user' && JSON.stringify(messages[0]).includes('You are manager.'))
      return ['Handoff', { agent: 'reviewer', task: 'inspect fruit.txt' }]
    if (messages.at(-1).role === 'user') return ['file_access_read', { fileName: 'fruit.txt' }]
    return 'finished'
  })
  await writeFile(path.join(workspace, 'fruit.txt'), 'nectarine-marker')
  const permission = 'danger-full-access'
  await call(chat + '/configuration', { permission, confirmFullAccess: true })
  for (const text of ['inspect', 'transfer', 'continue']) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text, permission })).status, 202)
    const state = await until(s => s.pending || !s.chat.active)
    assert.ok(!state.pending)
    assert.equal(state.rounds.at(-1).status, 'completed')
  }
  const snapshot = await until(() => true)
  const first = snapshot.rounds[0].items
  const reads = first.filter(i => i.text === 'file_access_read')
  assert.equal(reads.length, 2)
  for (const read of reads) {
    assert.ok(first.some(i => i.id === read.parent && ['researcher', 'reviewer'].includes(i.text)))
    assert.equal(read.detail, 'fruit.txt')
    assert.equal(read.status, 'completed')
  }
  const workers = seen.filter(s => /You are (researcher|reviewer)\./.test(JSON.stringify(s.messages[0])))
  assert.equal(workers.filter(s => JSON.stringify(s.messages.at(-1)).includes('nectarine-marker')).length, 4)
  for (const { tools } of workers) {
    const names = tools.map(t => t.function.name)
    assert.ok(names.includes('file_access_read'))
    assert.ok(!names.some(n => /^(run_shell|file_access_(write|edit|delete))$/.test(n)))
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('parallel workers isolate MCP discovery, queue duplicate call IDs and preserve sibling results on denial', webOptions, async t => {
  const invoked = []
  const service = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    if (!raw) return res.writeHead(405).end()
    const body = JSON.parse(raw)
    if (body.id == null) return res.writeHead(202).end()
    if (!['initialize','tools/list','tools/call'].includes(body.method))
      return res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
        jsonrpc: '2.0', id: body.id, error: { code: -32601, message: 'unsupported' }
      }))
    if (body.method === 'tools/call') invoked.push(body.params.name)
    const result = body.method === 'initialize'
      ? { protocolVersion: body.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fruit', version: '1' } }
      : body.method === 'tools/list' ? { tools: ['apple', 'pear'].map(name => ({ name, inputSchema: { type: 'object', properties: {} } })) }
      : { content: [{ type: 'text', text: 'fruit-result' }] }
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: body.id, result }))
  })
  service.listen(0, '127.0.0.1')
  await once(service, 'listening')
  t.after(() => { service.closeAllConnections(); service.close() })
  const steps = new Map()
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages }) => {
    const role = JSON.stringify(messages[0]).match(/You are (\w+)\./)?.[1]
    const step = steps.get(role) ?? 0
    steps.set(role, step + 1)
    if (role === 'manager') return step ? 'summary' : ['Fanout', { agents: ['researcher', 'reviewer'], task: 'inspect' }]
    const item = role === 'researcher' ? 'apple' : 'pear'
    if (!step) return ['search_mcp_tools', { query: item }, 'find']
    if (step === 1 || (role === 'reviewer' && step === 2)) return ['mcp__fruit__' + item, {}, 'same-' + step]
    return 'orchard-success'
  }, { mcp: 'http://127.0.0.1:' + service.address().port + '/mcp' })
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'fanout' })).status, 202)
  const prompts = new Set()
  const waiting = s => s.rounds.at(-1)?.items.filter(i => i.status === 'waiting') ?? []
  let state = await until(s => !s.chat.active || waiting(s).length === 2)
  assert.equal(waiting(state).length, 2, JSON.stringify(state.rounds.at(-1)))
  assert.equal(new Set(waiting(state).map(i => i.parent)).size, 2)
  for (let i = 0; i < 3; i++) {
    const request = state.pending
    assert.ok(request && !prompts.has(request.id))
    prompts.add(request.id)
    const allow = request.child.name === 'researcher'
    assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge: request.id, allow })).status, 204)
    state = await until(s => !s.chat.active || (s.pending && !prompts.has(s.pending.id)))
  }
  assert.deepEqual(invoked, ['apple'])
  const sessions = path.join(workspace, '..', 'maf', 'sessions')
  const journals = (await readdir(sessions, { recursive: true })).filter(f => path.basename(f) === 'usage')
  assert.equal(journals.length, 1)
  const charges = JSON.parse(await readFile(path.join(sessions, journals[0]), 'utf8'))
  assert.equal(Object.keys(charges.children).length, 2)
  assert.equal(charges.tokens, charges.roles.manager + charges.roles.researcher + charges.roles.reviewer)
  assert.equal(Object.values(charges.children).reduce((sum, n) => sum + n), charges.tokens - charges.roles.manager)
  const entries = await readdir(path.dirname(path.join(sessions, journals[0])))
  assert.equal(entries.filter(f => f.startsWith('model-')).length, seen.length)
  assert.ok(entries.every(f => !f.endsWith('.tmp')))
  const round = state.rounds.at(-1)
  assert.equal(round.status, 'completed')
  assert.equal(round.items.find(i => i.text === 'researcher').status, 'completed')
  assert.equal(round.items.find(i => i.text === 'reviewer').status, 'failed')
  for (const frame of seen.filter(c => c.messages.at(-1).role === 'tool' && !JSON.stringify(c.messages[0]).includes('You are manager.'))) {
    const visible = frame.tools.filter(t => t.function.name.startsWith('mcp__fruit__')).map(t => t.function.name)
    assert.deepEqual(visible, [JSON.stringify(frame.messages[0]).includes('You are researcher.') ? 'mcp__fruit__apple' : 'mcp__fruit__pear'])
  }
  const result = JSON.stringify(seen.at(-1).messages.at(-1))
  assert.match(result, /tool_denied/)
  assert.match(result, /orchard-success/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('one child can exhaust its own quota without consuming the parent summary', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Fanout', { agents: ['researcher', 'reviewer'], task: 'inspect' }]
    if (JSON.stringify(messages[0]).includes('You are reviewer.')) return 'x'.repeat(7200)
    return messages.at(-1).role === 'tool' ? 'summary' : 'apple-success'
  }, { env: { HERON_MAF_MAX_TOKENS: '12000', HERON_MAF_CHILD_MAX_TOKENS: '1600', HERON_MAF_ROOT_RESERVE_TOKENS: '4000' } })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  const result = JSON.stringify(seen.at(-1).messages.at(-1))
  assert.match(result, /child_budget/)
  assert.match(result, /apple-success/)
  assert.equal(seen.length, 4)
  for (const request of seen.slice(1, 3)) assert.ok((request.max_completion_tokens ?? request.max_tokens) <= 1600)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('root reserve stops new child requests while the parent can finish', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, (_, step) => step === 1
    ? ['Fanout', { agents: ['researcher', 'reviewer'], task: 'collect' }] : 'summary',
  { env: { HERON_MAF_MAX_TOKENS: '10000', HERON_MAF_ROOT_RESERVE_TOKENS: '9999' } })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  assert.equal(seen.length, 2)
  assert.equal(JSON.stringify(seen[1].messages.at(-1)).match(/child_budget/g)?.length, 2)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('group chat charges successive rounds to one speaker budget', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['GroupChat', { agents: ['researcher'], topic: 'inspect', rounds: 3 }]
    if (messages.at(-1).role === 'tool') return 'summary'
    return 'a'.repeat(3000)
  }, { env: { HERON_MAF_CHILD_MAX_TOKENS: '2000' } })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  assert.match(JSON.stringify(seen.at(-1).messages.at(-1)), /child_budget/)
  assert.equal(seen.length, 4)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('fanout approvals are owned by the live parent, independent of duplicate model call IDs and revoked by cancellation', webOptions, async t => {
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages, tools }, step) => {
    if (step === 1) return ['Handoff', { agent: 'implementer', task: 'prepare' }]
    if (step === 2 || messages.at(-1).role !== 'user') return 'finished'
    if (tools.some(t => t.function.name === 'Fanout'))
      return ['Fanout', { agents: ['manager', 'implementer'], task: 'collect' }]
    return ['file_access_write', { fileName: 'sample-' + step + '.txt', content: 'plum' }, 'same']
  })
  const permission = 'danger-full-access'
  await call(chat + '/configuration', { permission, confirmFullAccess: true })
  await call(chat + '/turns', { id: crypto.randomUUID(), text: 'prepare', permission })
  await until(s => !s.chat.active)
  async function delegate() {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text: 'collect tasks', permission })).status, 202)
    const state = await until(s => !s.chat.active || (s.pending && !s.pending.child) ||
      s.rounds.at(-1)?.items.filter(i => i.status === 'waiting').length === 2)
    assert.ok(state.pending?.child, JSON.stringify(state.rounds.at(-1)))
    assert.ok(state.targets.some(a => a.id === state.pending.child.id))
    return { route: chat + '/turns/' + id, first: state.pending }
  }
  const { route, first } = await delegate()
  for (const worker of seen.slice(3)) {
    const names = worker.tools.map(tool => tool.function.name)
    assert.ok(names.includes('file_access_write'))
    assert.match(worker.tools.find(t => t.function.name === 'run_shell').function.description, /sandboxed/)
    assert.ok(!names.includes('Spawn'))
  }
  const answer = (request, allow) => call(route + '/approve', { challenge: request.id, allow })
  assert.equal((await answer(first, false)).status, 204)
  const { pending: second } = await until(s => s.pending && s.pending.id !== first.id)
  assert.notEqual(first.child.id, second.child.id)
  assert.equal((await answer(first, true)).status, 409)
  assert.equal((await answer(second, true)).status, 204)
  const done = await until(s => !s.chat.active)
  assert.equal(done.rounds.at(-1).status, 'completed')
  assert.ok(!JSON.stringify(done.rounds).includes(second.id))
  const file = request => path.join(workspace, JSON.parse(request.arguments).fileName)
  assert.ok(!existsSync(file(first)))
  assert.ok(existsSync(file(second)))
  const cancelled = await delegate()
  assert.equal((await call(cancelled.route + '/cancel', {})).status, 204)
  const stopped = await until(s => !s.chat.active)
  assert.equal(stopped.rounds.at(-1).status, 'cancelled')
  assert.equal((await call(cancelled.route + '/approve', { challenge: cancelled.first.id, allow: true })).status, 409)
  assert.ok(!existsSync(file(cancelled.first)))
})

test('Git suggestions send only the chosen workspace diff on request to the resolved local model', webOptions, async t => {
  const git = process.platform === 'win32' ? path.join(process.env.ProgramFiles, 'Git', 'cmd', 'git.exe') : '/usr/bin/git'
  if (!existsSync(git)) return t.skip('requires Git')
  const { call, chat, workspace, seen } = await webFixture(t, () => 'chore: sort fruit')
  const run = (...args) => execFileSync(git, args, { cwd: workspace, windowsHide: true, env: {
    ...Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^GIT_/i.test(key))),
    GIT_CONFIG_NOSYSTEM: '1', GIT_CONFIG_GLOBAL: process.platform === 'win32' ? 'NUL' : '/dev/null'
  } })
  run('init', '--quiet', '--template=')
  const ask = (method, data) => call('sidebar/git.' + method, { sessionId: chat.split('/')[1], ...data })
  const pin = commitModel => call('sidebar/settings.update', { patch: { pluginSettings: { git: { commitModel } } } })
  const route = { provider: 'fixture', model: 'sample' }
  const status = await (await ask('status')).json()
  assert.equal(status.isRepo, true)
  for (const key of ['upstream', 'ahead', 'behind']) assert.equal(Object.hasOwn(status, key), false)
  const catalog = await (await ask('models')).json()
  assert.ok(catalog.providers.some(p => p.provider === route.provider && p.models.some(m => m.id === route.model)))
  assert.deepEqual(await (await ask('commit-model')).json(), { route, pinned: false })
  assert.equal((await ask('suggest-message')).status, 400)
  await writeFile(path.join(workspace, 'fruit.txt'), 'pear')
  run('add', '--', 'fruit.txt')
  await writeFile(path.join(workspace, 'fruit.txt'), 'kiwi')
  await writeFile(path.join(workspace, 'basket.txt'), 'hidden')
  assert.equal((await ask('suggest-message', { repoRoot: '..' })).status, 403)
  await pin('missing/unknown')
  assert.equal((await ask('suggest-message')).status, 409)
  await pin('fixture/sample')
  assert.deepEqual(await (await ask('commit-model')).json(), { route, pinned: true })
  assert.equal(seen.length, 0)
  assert.deepEqual(await (await ask('suggest-message')).json(), { ...route, message: 'chore: sort fruit' })
  assert.equal(seen.length, 1)
  assert.equal(seen[0].model, route.model)
  assert.ok(!seen[0].tools?.length)
  assert.match(JSON.stringify(seen[0].messages), /pear/)
  assert.doesNotMatch(JSON.stringify(seen[0].messages), /kiwi|basket|hidden/)
  run('rm', '--quiet', '--cached', '--force', '--', 'fruit.txt')
  assert.equal((await ask('suggest-message')).status, 200)
  assert.match(JSON.stringify(seen[1].messages), /basket\.txt/)
  assert.doesNotMatch(JSON.stringify(seen[1].messages), /kiwi|hidden/)
})
