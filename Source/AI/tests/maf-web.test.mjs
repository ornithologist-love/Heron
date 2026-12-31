// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync } from 'node:fs'
import { mkdir, mkdtemp, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import { childTranscript } from '../packages/dsh-web/bridge/child-transcript.js'
import test from 'node:test'
import { runtimeBinary } from './maf-runtime.mjs'
import { zstdCompressSync } from 'node:zlib'

const dll = runtimeBinary({ override: process.env.HERON_TEST_RUNTIME_DLL })

const webOptions = { timeout: 35000 }

// Anchor: Docs/architecture/ARCHITECTURE.md#html-document-preview
test('only the isolated HTML preview response permits document scripts', webOptions, async t => {
  const state = await mkdtemp(path.join(tmpdir(), 'maf-html-preview-'))
  const child = spawn('dotnet', [dll, '--web', '--state-dir', state], {
    windowsHide: true, signal: t.signal, env: { ...Object.fromEntries(Object.entries(process.env)
      .filter(([key]) => !/HERON_|PROXY|TOKEN|API_KEY/i.test(key))), HOME: state, USERPROFILE: state, LOCALAPPDATA: state },
  })
  const closed = once(child, 'close')
  t.after(async () => { child.stdin.end(); await closed; await rm(state, { recursive: true, force: true }) })
  const [line] = await once(createInterface({ input: child.stdout }), 'line')
  const { origin } = new URL(JSON.parse(line).url)
  const host = await fetch(origin + '/index.html')
  const frame = await fetch(origin + '/html-preview-frame.html')
  assert.equal(host.status, 200)
  assert.equal(frame.status, 200)
  const hostPolicy = host.headers.get('content-security-policy')
  const framePolicy = frame.headers.get('content-security-policy')
  assert.match(hostPolicy, /default-src 'self'/)
  assert.doesNotMatch(hostPolicy, /(?:^|;)\s*script-src[^;]*'unsafe-inline'/)
  assert.match(framePolicy, /(?:^|;)\s*sandbox allow-scripts\s*(?:;|$)/)
  assert.match(framePolicy, /frame-ancestors 'self'/)
  assert.match(framePolicy, /default-src 'none'/)
  await Promise.all([host.text(), frame.text()])
})

const patch = body => ['apply_patch', { input: '*** Begin Patch\n' + body + '\n*** End Patch' }]
const readFruit = ['exec_command', { cmd: 'cat fruit.txt' }]

async function webFixture(t, decide, { mcp, keepAlive = false, env, usage, limits, roles, desktop = false, orchestrate = true, peer } = {}) {
  const dir = await mkdtemp(path.join(tmpdir(), 'maf-browser-'))
  const workspace = path.join(dir, 'workspace')
  await mkdir(workspace)
  const config = path.join(dir, 'peers.json')
  if (peer) await writeFile(config, JSON.stringify({ discoverLocalAgents: false,
    externalAgents: ['acp', 'codex'].map(protocol => ({ id: protocol, protocol, model: 'fixture', effort: 'low',
      command: process.execPath, args: ['--input-type=module', '-e', 'await (' + peer.toString() + ')()'] })) }))
  const seen = []
  if (mcp) {
    const file = path.join(dir, 'fruit-mcp.json')
    await writeFile(file, JSON.stringify({ mcpServers: { fruit: { url: mcp, keepAlive, failOnStartupError: !keepAlive } } }))
    env = { HERON_MAF_MCP_CONFIG: file }
  }
  if (roles) {
    const file = path.join(dir, 'agent-roles.json')
    await writeFile(file, JSON.stringify(roles))
    env = { ...env, HERON_MAF_ROLES: file }
  }
  const model = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    // Background titles are independent of the scripted conversation.
    const body = JSON.parse(raw)
    const title = body.messages?.length === 2 && body.messages[0].content?.startsWith?.('只为用户首条消息生成简短会话标题')
    const step = title ? 0 : seen.push(body)
    const reply = title ? 'Orchard' : await decide(body, step)
    if (typeof reply === 'function') return reply(res)
    if (reply?.error) {
      res.writeHead(400, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify(reply))
      return
    }
    const call = Array.isArray(reply) && reply
    const delta = call ? { tool_calls: [{ index: 0, id: call[2] ?? 'call-' + step, type: 'function',
      function: { name: call[0], arguments: JSON.stringify(call[1]) } }] } : { content: reply ?? 'plum' }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const emit = (delta, finish_reason = null) => res.write('data: ' + JSON.stringify({ id: 'sample', created: 1, model: 'sample',
      object: 'chat.completion.chunk', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n')
    // Both empty and null finish reasons denote an unfinished stream.
    emit({ role: 'assistant' }, '')
    for (const chunk of reply?.preview ?? []) emit(chunk)
    if (reply?.pause) await reply.pause
    if (reply?.disconnect) return res.end()
    emit(delta); emit({}, call ? 'tool_calls' : 'stop')
    const used = typeof usage === 'function' ? usage(body, step) : usage
    if (used) res.write('data: ' + JSON.stringify({ id: 'sample', created: 1, model: 'sample',
      object: 'chat.completion.chunk', choices: [], usage: used }) + '\n\n')
    res.end('data: [DONE]\n\n')
  })
  model.listen(0, '127.0.0.1')
  await once(model, 'listening')
  const shellToken = crypto.randomUUID().replaceAll("-", "")
  const requests = [], completed = []
  let scheduled, watch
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
    child = spawn('dotnet', [dll, '--web', '--state-dir', dir, '--workspace', workspace,
      ...(peer ? ['--config', config] : []), ...(desktop ? ['--token', shellToken] : [])], {
      windowsHide: true, signal: t.signal, env: { ...Object.fromEntries(Object.entries(process.env)
        .filter(([k]) => !/HERON_|PROXY|TOKEN|API_KEY/i.test(k))), HOME: dir, USERPROFILE: dir, LOCALAPPDATA: dir, ...(desktop && { HERON_DESKTOP_AUTOMATION: "1" }), ...env }
    })
    closed = once(child, 'close')
    const output = createInterface({ input: child.stdout })
    const [line] = await once(output, 'line')
    if (desktop) output.on('line', line => {
      const frame = JSON.parse(line)
      if (frame.event === 'turn-completed') completed.push(frame)
      if (frame.kind === 'desktopTools') {
        requests.push(frame.data)
        const result = frame.data.action === 'list'
          ? [{ id: 'direct', name: 'sample_direct', description: 'Check inventory', readOnly: true, alwaysVisible: true,
              parameters: { type: 'object', properties: {} } },
            { id: 'fixture', name: 'sample_lookup', description: 'Find a fruit', readOnly: true,
              parameters: { type: 'object', properties: { query: { type: 'string' } } } }]
          : { fruit: 'nectarine' }
        child.stdin.write(JSON.stringify({ id: frame.id, result, done: true }) + '\n')
        return
      }
      if (frame.kind !== 'desktopAutomation') return
      requests.push(frame.data)
      child.stdin.write(JSON.stringify({ id: frame.id, result: { enabled: false }, done: true }) + '\n')
    })
    const ready = JSON.parse(line)
    assert.equal(ready.runtime, 'maf')
    assert.equal(ready.pid, child.pid)
    const url = new URL(ready.url)
    watch = (id, ...directories) => {
      const socket = new WebSocket('ws://' + url.host + '/file-stream/' + id, ['heron-files', url.searchParams.get('auth')])
      socket.onopen = () => socket.send(JSON.stringify(directories))
      return socket
    }
    const headers = { authorization: 'Bearer ' + url.searchParams.get('auth'), 'content-type': 'application/json' }
    assert.equal((await fetch(url.origin + '/api/bootstrap')).status, 401)
    scheduled = (body, trusted = true, route = 'scheduled-turn', method = 'POST') => fetch(url.origin + '/heron-ai-host/' + route, {
      method, headers: trusted ? { ...headers, authorization: 'Bearer ' + shellToken } : headers,
      body: JSON.stringify(body), signal: t.signal
    })
    return (route, body, method = body ? 'POST' : 'GET', extraHeaders = {}) => fetch(url.origin + '/api/' + route, {
      method, headers: { ...headers, ...extraHeaders }, body: JSON.stringify(body), signal: t.signal
    })
  }
  let call = await launch()
  const { id: key } = await (await call('models', { provider: 'fixture', model: 'sample', api: 'openai-completions', ...limits,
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
  async function restart(prepare) {
    await shutdown()
    await prepare?.(dir)
    call = await launch()
  }
  return { requests, completed, watch, scheduled: (...args) => scheduled(...args), call: (...args) => call(...args), chat, workspace, until, restart, seen,
    endpoint: 'http://127.0.0.1:' + model.address().port + '/v1' }
}

async function legacyChat(dir, id, { parentSession, interactive = true, version = 4, events = [] } = {}) {
  const folder = path.join(dir, 'dsh', 'sessions', 'orchard', id)
  await mkdir(folder, { recursive: true })
  const source = interactive ? { kind: 'user', rpcId: crypto.randomUUID() } : { kind: 'user' }
  const lines = [
    { type: 'session', version, id, cwd: dir, parentSession },
    { type: 'session/title', data: { title: id } },
    { type: 'user/message', data: { source, content: [{ type: 'text', text: 'pick' }] } },
    { type: 'assistant/message', data: { message: { content: [{ type: 'text', text: 'pear' }] } } },
    ...events
  ]
  const data = Buffer.from(lines.map((item, seq) => JSON.stringify({ ...item, seq })).join('\n'))
  await writeFile(path.join(folder, 'session.v' + version + '.jsonl.zstd'), zstdCompressSync(data))
}

// Anchor: Docs/architecture/dsh-customization.md#session-and-message-feedback
test('local feedback is durable and session-scoped, with versioned rating mutations', webOptions, async t => {
  const { call, chat, restart, until, seen } = await webFixture(t, () => 'feedback fixture')
  const turn = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id: turn, text: 'first prompt' })).status, 202)
  const { rounds } = await until(state => !state.chat.active && state.rounds.length > 0)
  const assistant = rounds[0].items.findIndex(item => item.role === 'assistant')
  assert.ok(assistant >= 0)
  const root = chat + '/feedback', messages = root + '/messages'
  const get = async (route, body, method) => {
    const response = await call(route, body, method)
    assert.equal(response.status, 200)
    return response.json()
  }
  const note = 'private feedback remark'
  assert.equal((await call(messages, undefined, 'GET', { 'X-Forwarded-For': '192.0.2.1' })).status, 403)
  assert.equal((await get(root, { text: '  ' + note + '  ' })).value.recorded, true)
  const put = { messageId: `${turn}/${assistant}`, rating: 'positive', ifVersion: null, note }
  assert.equal((await get(messages, { ...put, messageId: `${turn}/0` }, 'PUT')).error.code, 'target-not-found')
  assert.equal((await get(messages, { ...put, note: '界'.repeat(1500) }, 'PUT')).error.code, 'note-too-large')
  const first = (await get(messages, put, 'PUT')).value
  assert.equal((await get(messages, put, 'PUT')).value.version, first.version)
  const race = { ...put, rating: 'negative' }
  assert.equal((await get(messages, race, 'PUT')).error.current.version, first.version)
  const second = (await get(messages, { ...race, ifVersion: first.version }, 'PUT')).value
  assert.notEqual(second.version, first.version)
  assert.equal(second.createdAt, first.createdAt)
  const fork = (await (await call(chat + '/fork', {})).json()).id
  assert.ok(fork)
  assert.deepEqual((await get('chats/' + fork + '/feedback/messages')).value.items, [])
  await restart(async dir => {
    const file = path.join(dir, 'maf', 'web', chat + '.json')
    const saved = JSON.parse(await readFile(file, 'utf8')).feedback
    assert.equal(saved.remarks[0].text, note)
  })
  assert.deepEqual((await get(messages)).value.items, [second])
  const secondTurn = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id: secondTurn, text: 'second prompt' })).status, 202)
  const updated = await until(state => !state.chat.active && state.rounds.at(-1)?.id === secondTurn)
  assert.ok(!JSON.stringify(updated).includes(note))
  assert.ok(!JSON.stringify(seen).includes(note))
  const retract = version => get(messages + '/retract', { messageId: put.messageId, ifVersion: version })
  assert.equal((await retract(first.version)).error.current.version, second.version)
  assert.equal((await retract(second.version)).value.absent, true)
  assert.equal((await retract(second.version)).value.absent, true)
  assert.ok((await call(chat, { archived: true }, 'PATCH')).ok)
  assert.ok((await call(chat, undefined, 'DELETE')).ok)
  assert.equal((await get(messages)).error.code, 'session-not-found')
  await restart(async dir => {
    const file = path.join(dir, 'maf', 'web', chat + '.json')
    assert.equal(JSON.parse(await readFile(file, 'utf8')).feedback, undefined)
  })
})

// Anchor: Docs/architecture/extensions.md#skills-and-tools
test('local skill inventory and loading use the same personal sources without exposing them to unattended turns', webOptions, async t => {
  const { call, chat, scheduled, until, seen, restart } = await webFixture(t, (request, step) => {
    if (step === 1) return ['load_skill', { skillName: 'pear' }]
    return 'done'
  }, { desktop: true })
  await restart(async dir => {
    async function skill(folder, name, marker) {
      const target = path.join(dir, folder, 'skills', name)
      await mkdir(target, { recursive: true })
      await writeFile(path.join(target, 'SKILL.md'), `---\nname: ${name}\ndescription: ${marker}\n---\nBody: ${marker}`)
    }
    await skill('.agents', 'pear', 'local-pear')
    await skill('.claude', 'pear', 'shadow-pear')
    await skill('.codex', 'plum', 'personal-plum')
  })
  const catalog = await (await call('skills')).json()
  assert.deepEqual(catalog.filter(s => s.personal).map(({ name, description }) => [name, description]).sort(),
    [['pear', 'local-pear'], ['plum', 'personal-plum']])
  const caps = await (await call('capabilities')).json()
  assert.deepEqual(caps.skills, catalog)
  assert.equal((await call('skills', undefined, 'GET', { 'X-Forwarded-For': '192.0.2.1' })).status, 403)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'use pear' })).status, 202)
  await until(s => !s.chat.active)
  assert.ok(seen[0].tools.some(t => t.function.name === 'load_skill'))
  assert.match(JSON.stringify(seen[1].messages.filter(m => m.role === 'tool')), /Body: local-pear/)
  const state = (await until(() => true)).chat
  assert.equal((await scheduled({ taskID: 'skills', runID: 'private', sessionID: state.id, permission: 'read-only', text: 'scheduled' })).status, 200)
  await until(s => !s.chat.active)
  // Bundled skills can still be allowed in an unattended run; personal skills cannot.
  assert.doesNotMatch(JSON.stringify(seen.at(-1).messages.filter(m => m.role === 'system')), /personal-plum|local-pear|shadow-pear/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('DSH history survives late host registration and repairs only unchanged automatic archives', webOptions, async t => {
  const { workspace, call, restart, scheduled, until, seen } = await webFixture(t, () => 'plum', { desktop: true })
  const project = path.join(workspace, 'orchard')
  const catalog = async () => (await (await call('bootstrap')).json()).chats.filter(c => c.workspace === project)
  const names = ['plum', 'apple', 'pear']
  await restart(async dir => {
    await mkdir(project)
    await mkdir(path.join(dir, 'dsh', 'storages'), { recursive: true })
    await writeFile(path.join(dir, 'dsh', 'storages', 'workspace.json'), JSON.stringify({
      global: { workspaceIds: ['fruit'], archivedSessionIds: ['pear'], pinnedSessionIds: ['plum'] },
      tables: { workspaces: { fruit: { path: project, sessionIds: names } } }
    }))
    await writeFile(path.join(dir, 'dsh', 'heron-ai-workspaces.json'), JSON.stringify({ fruit: { source: 'host' } }))
    for (const name of names) await legacyChat(dir, name)
  })
  const initial = await catalog()
  assert.equal(initial.length, 3)
  for (const row of initial) await until(() => true, 'chats/' + row.id)
  const rows = await catalog()
  const plum = rows.find(c => c.title === 'plum')
  const apple = rows.find(c => c.title === 'apple')
  assert.deepEqual(rows.filter(c => c.archived).map(c => c.title), ['pear'])
  assert.equal((await call('chats/' + plum.id + '/turns', { id: crypto.randomUUID(), text: 'early' })).status, 409)
  assert.ok((await call('chats/' + apple.id, { archived: true }, 'PATCH')).ok)
  await restart(async dir => {
    // Older builds persisted "archived" at the original timestamp before the host sent its roots.
    const file = path.join(dir, 'maf', 'web', 'chats', plum.id + '.json')
    const doc = JSON.parse(await readFile(file, 'utf8'))
    await writeFile(file, JSON.stringify({ ...doc, archived: true, dshSource: undefined }))
    const report = JSON.parse(execFileSync('dotnet', [dll, '--migrate-history', '--dry-run', '--state-dir', dir], { windowsHide: true }))
    assert.equal(report.wouldUnarchive, 1)
    assert.equal(JSON.parse(await readFile(file, 'utf8')).archived, true)
  })
  assert.ok((await scheduled({ candidates: [{ id: 'fruit', name: 'Fruit', ready: true,
    roots: [{ label: 'trees', path: project }] }] }, true, 'workspaces/host', 'PUT')).ok)
  const active = (await catalog()).filter(c => !c.archived)
  assert.deepEqual(active.map(c => c.id), [plum.id])
  assert.deepEqual((await (await call('workspace-layout')).json()).pins, [plum.id])
  const route = 'chats/' + plum.id
  const loaded = await until(() => true, route)
  assert.deepEqual(loaded.seed.map(i => i.text), ['pick', 'pear'])
  assert.equal(loaded.chat.permission, 'read-only')
  assert.equal(loaded.chat.dshHistory, true)
  assert.equal((await call(route + '/turns', { id: crypto.randomUUID(), text: 'more' })).status, 409)
  assert.equal((await call(route + '/fork', {})).status, 409)
  assert.equal((await call(route + '/compact', {})).status, 409)
  assert.equal(seen.length, 0)
  const resume = async () => (await call(route + '/turns', { id: crypto.randomUUID(), mode: 'compact-history', text: '' })).json()
  const { id } = await resume()
  assert.ok(id && id !== plum.id)
  assert.equal(seen.length, 1)
  assert.match(JSON.stringify(seen[0].messages), /pick.*pear/)
  assert.ok(!seen[0].tools?.length)
  await restart()
  assert.equal((await resume()).id, id)
  assert.equal(seen.length, 1)
  assert.deepEqual((await until(() => true, route)).seed, loaded.seed)
  const continued = 'chats/' + id
  const state = await until(() => true, continued)
  assert.equal(state.chat.workspace, project)
  assert.ok(state.chat.contextTokens > 0)
  assert.deepEqual(state.seed.map(i => [i.role, i.text]), [['compaction', 'plum']])
  assert.equal((await call(continued + '/turns', { id: crypto.randomUUID(), text: 'more' })).status, 202)
  assert.equal((await until(s => !s.chat.active, continued)).rounds.at(-1).status, 'completed')
  const input = seen.at(-1).messages.filter(m => m.role === 'user').map(m => m.content).join(' ')
  assert.match(input, /plum[\s\S]*more/)
  assert.doesNotMatch(input, /pick|pear/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('DSH continuation preserves context without restoring an unavailable workspace', webOptions, async t => {
  const { workspace, call, restart, scheduled, until, seen } = await webFixture(t, () => 'orchard summary', { desktop: true })
  const project = path.join(workspace, 'removed-orchard')
  await restart(async dir => {
    await mkdir(project)
    await mkdir(path.join(dir, 'dsh', 'storages'), { recursive: true })
    await writeFile(path.join(dir, 'dsh', 'storages', 'workspace.json'), JSON.stringify({
      global: { workspaceIds: ['fruit'] }, tables: { workspaces: { fruit: { path: project, sessionIds: ['pear'] } } }
    }))
    await legacyChat(dir, 'pear')
  })
  assert.ok((await scheduled({ candidates: [{ id: 'fruit', name: 'Fruit', ready: true,
    roots: [{ label: 'trees', path: project }] }] }, true, 'workspaces/host', 'PUT')).ok)
  const { chats } = await (await call('bootstrap')).json()
  const source = 'chats/' + chats.find(c => c.dshHistory && c.workspace === project).id
  const before = await until(() => true, source)
  await rm(project, { recursive: true })

  const resume = () => call(source + '/turns', { id: crypto.randomUUID(), mode: 'compact-history', text: '' })
  const result = await resume()
  assert.equal(result.status, 200)
  const { id } = await result.json()
  const route = 'chats/' + id
  const migrated = await until(() => true, route)
  assert.equal(migrated.chat.workspace, workspace)
  assert.equal(migrated.chat.permission, 'read-only')
  assert.deepEqual(migrated.seed.map(i => [i.role, i.text]), [['compaction', 'orchard summary']])
  assert.equal((await until(() => true, source)).chat.workspace, project)
  assert.deepEqual((await until(() => true, source)).seed, before.seed)
  assert.equal((await (await resume()).json()).id, id)
  assert.equal(seen.length, 1)
  assert.ok(!seen[0].tools?.length)

  assert.equal((await call(route + '/turns', { id: crypto.randomUUID(), text: 'continue' })).status, 202)
  await until(s => s.rounds.at(-1)?.status === 'completed', route)
  assert.match(seen.at(-1).messages.filter(m => m.role === 'user').map(m => m.content).join(' '), /orchard summary[\s\S]*continue/)
  assert.equal(existsSync(project), false)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('DSH continuation asks the selected model to summarize only the checkpoint and uncovered tail', webOptions, async t => {
  const { restart, call, seen, until, endpoint, chat } = await webFixture(t, () => 'ripe', { desktop: true })
  const summary = [{ type: 'text', text: 'orchard notes' }]
  const checkpoint = [
    { type: 'compaction/summary', data: { compactionId: 'fruit', summary, shadowedSeqs: [2, 3] } },
    { type: 'user/message', data: { source: { kind: 'compact-checkpoint', compactionId: 'fruit' }, content: summary } },
    { type: 'compaction/end', data: { compactionId: 'fruit' } }
  ]
  await restart(async dir => {
    await legacyChat(dir, 'complete', { events: checkpoint })
    await legacyChat(dir, 'partial', { events: [...checkpoint,
      { type: 'user/message', data: { source: { kind: 'user' }, content: [{ type: 'text', text: 'plant plums' }] } }
    ] })
  })
  await call('history/ready')
  const { id: model } = await (await call('models', { provider: 'grove', model: 'citrus', api: 'openai-completions', endpoint })).json()
  assert.ok((await call(chat + '/configuration', { model: (await until(() => true)).chat.model })).ok)
  const { chats, defaultModel } = await (await call('bootstrap')).json()
  assert.notEqual(defaultModel, model)
  const resume = async title => {
    const route = 'chats/' + chats.find(c => c.title === title).id
    assert.ok((await call(route + '/configuration', { model })).ok)
    // A stale tab cannot submit private history to a different channel.
    const compact = historyModel => call(route + '/turns', { id: crypto.randomUUID(), mode: 'compact-history', text: '', historyModel })
    assert.equal((await compact(defaultModel)).status, 409)
    const { id } = await (await compact(model)).json()
    const state = await until(() => true, 'chats/' + id)
    assert.equal(state.chat.model, model)
    assert.equal(state.seed[0].text, 'ripe')
    assert.equal(seen.at(-1).model, 'citrus')
  }
  await resume('complete')
  await resume('partial')
  assert.equal(seen.length, 2)
  assert.match(JSON.stringify(seen[0].messages), /orchard notes/)
  assert.match(JSON.stringify(seen[1].messages), /orchard notes.*plant plums/)
  assert.doesNotMatch(JSON.stringify(seen), /pick|pear/)
  assert.equal((await (await call('bootstrap')).json()).defaultModel, defaultModel)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('DSH chats without a workspace index restore only interactive root history, once', webOptions, async t => {
  const { workspace, call, restart, until, endpoint } = await webFixture(t, () => 'plum',
    { desktop: true, env: { HERON_MAF_PROVIDER_CATALOG: 'offline' } })
  await restart(async dir => {
    await rm(path.join(dir, 'maf', 'web', 'models.json'))
    await legacyChat(dir, 'plum', { version: 3 })
    await legacyChat(dir, 'branch', { parentSession: 'plum' })
    await legacyChat(dir, 'scheduled', { interactive: false })
  })
  const catalog = async () => (await (await call('bootstrap')).json()).chats.filter(c => !c.blank)
  const rows = await catalog()
  assert.equal(rows.length, 1)
  const route = 'chats/' + rows[0].id
  const loaded = await until(() => true, route)
  assert.equal(loaded.chat.title, 'plum')
  assert.equal(loaded.chat.workspace, workspace)
  assert.equal(loaded.chat.archived, false)
  assert.equal(loaded.chat.model, '')
  assert.deepEqual(await (await call(route + '/commands')).json(), [])
  const { id: model } = await (await call('models', { provider: 'fruit', model: 'pear', api: 'openai-completions', endpoint })).json()
  assert.ok((await call(route + '/configuration', { model })).ok)
  await restart()
  assert.deepEqual((await catalog()).map(c => c.id), [rows[0].id])
  assert.ok((await call(route, { archived: true }, 'PATCH')).ok)
  assert.ok((await call(route, undefined, 'DELETE')).ok)
  await restart()
  assert.deepEqual(await catalog(), [])
})

// Anchor: Docs/architecture/extensions.md#hosted-mcp-connector
test('optional loopback MCP recovers in the background and reuses the connection across turns and checks', webOptions, async t => {
  let online = false
  let connects = 0
  let failed = 0
  let tool = 'apple'
  const service = createServer(async (req, res) => {
    if (req.method !== 'POST') return res.writeHead(405).end()
    let raw = ''
    for await (const chunk of req) raw += chunk
    const body = JSON.parse(raw)
    if (!online) { failed++; return res.writeHead(503).end() }
    if (body.id == null) return res.writeHead(202).end()
    if (!['initialize', 'tools/list', 'ping'].includes(body.method))
      return res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({
        jsonrpc: '2.0', id: body.id, error: { code: -32601, message: 'unsupported' }
      }))
    if (body.method === 'initialize') connects++
    const result = body.method === 'initialize'
      ? { protocolVersion: body.params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fruit', version: '1' } }
      : body.method === 'tools/list' ? { tools: [{ name: tool, inputSchema: { type: 'object' } }] } : {}
    res.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ jsonrpc: '2.0', id: body.id, result }))
  })
  service.listen(0, '127.0.0.1')
  await once(service, 'listening')
  t.after(() => { service.closeAllConnections(); service.close() })
  const { call, chat, until } = await webFixture(t, () => 'done', {
    mcp: 'http://127.0.0.1:' + service.address().port + '/mcp', keepAlive: true, orchestrate: false,
  })
  const wait = async condition => {
    const deadline = Date.now() + 12000
    do {
      if (await condition()) return
      await new Promise(resolve => setTimeout(resolve, 100))
    } while (Date.now() < deadline)
    assert.fail(JSON.stringify({ message: 'MCP did not reach the expected background state', failed, connects, connector: await read() }))
  }
  const read = async () => (await (await call('capabilities')).json()).personal.find(s => s.name === 'fruit')
  const turn = async () => {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text: 'inspect' })).status, 202)
    await until(s => !s.chat.active && s.rounds.at(-1)?.id === id)
  }
  await wait(() => failed > 0)
  assert.equal((await read()).connectionStatus, 'connecting')
  await turn()
  online = true
  await wait(async () => (await read()).toolNames?.includes('mcp__fruit__apple'))
  await turn()
  assert.deepEqual((await (await call('capabilities/mcp', { name: 'fruit' })).json()).tools, ['mcp__fruit__apple'])
  assert.equal(connects, 1)
  online = false
  await wait(async () => (await read()).connectionStatus === 'connecting')
  tool = 'pear'
  online = true
  await wait(async () => (await read()).toolNames?.includes('mcp__fruit__pear'))
  assert.equal(connects, 2)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#host-runtime-events
test('desktop plugin tools use the local workspace and deferred discovery', webOptions, async t => {
  const { call, chat, until, requests, seen, workspace } = await webFixture(t, (_, step) =>
    step === 1 ? ['tool_search', { query: 'sample_lookup' }] :
    step === 2 ? ['sample_lookup', { query: 'fruit' }] : 'finished',
    { desktop: true, env: { HERON_DESKTOP_TOOLS: '1', HERON_DESKTOP_AUTOMATION: '0' }, orchestrate: false })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect' })).status, 202)
  await until(s => !s.chat.active || s.pending)
  assert.deepEqual(requests.filter(r => r.action === 'invoke'), [
    { action: 'invoke', workspace, id: 'fixture', name: 'sample_lookup', arguments: { query: 'fruit' } }
  ])
  assert.ok(seen[0].tools.some(t => t.function.name === 'sample_direct'))
  assert.ok(!seen[0].tools.some(t => t.function.name === 'sample_lookup'))
  assert.ok(seen[1].tools.some(t => t.function.name === 'sample_lookup'))
  assert.match(JSON.stringify(seen[2].messages), /nectarine/)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#host-runtime-events
test('the desktop receives a live completion event only for successful interactive turns', webOptions, async t => {
  const { call, chat, until, restart, scheduled, completed } = await webFixture(t,
    (_, step) => step === 2 ? { error: { message: 'fixture failure' } } : 'answer body',
    { desktop: true, orchestrate: false })
  const submit = async (id, text, expected) => {
    assert.equal((await call(chat + '/turns', { id, text })).status, 202)
    const state = await until(s => !s.chat.active && s.rounds.at(-1)?.id === id)
    assert.equal(state.rounds.at(-1).status, expected)
    return state.chat
  }
  const turnId = crypto.randomUUID()
  const { id: sessionId } = await submit(turnId, 'fixture prompt', 'completed')
  await submit(crypto.randomUUID(), 'fixture error', 'failed')
  const response = await scheduled({ taskID: 'completion', runID: 'scheduled', sessionID: sessionId, text: 'scheduled', permission: 'read-only' })
  assert.equal(response.status, 200)
  const { turnID } = await response.json()
  assert.equal((await until(s => !s.chat.active && s.rounds.at(-1)?.id === turnID)).rounds.at(-1).status, 'completed')
  await restart()
  assert.deepEqual(completed.map(({ title, ...event }) => {
    assert.ok(title && !title.includes('answer body'))
    return event
  }), [{ event: 'turn-completed', sessionId, turnId }])
})

// Anchor: Docs/architecture/ARCHITECTURE.md#headless-mcp
test('local workspace stdio gets only the active project and never starts for a scheduled turn', webOptions, async t => {
  const { call, chat, until, scheduled, workspace, restart } = await webFixture(t, () => 'ripe',
    { mcp: 'http://127.0.0.1:1/apple', desktop: true, orchestrate: false })
  const log = path.join(workspace, '..', 'starts.txt')
  async function fruit() {
    const { createInterface } = await import('node:readline')
    const { appendFileSync } = await import('node:fs')
    appendFileSync(process.env.LOG_FILE, process.env.HERON_MCP_WORKSPACE + '\n')
    for await (const line of createInterface({ input: process.stdin })) {
      const { id, method, params } = JSON.parse(line)
      if (id == null) continue
      if (method !== 'initialize' && method !== 'tools/list') {
        console.log(JSON.stringify({ jsonrpc: '2.0', id, error: { code: -32601, message: 'Unsupported' } }))
        continue
      }
      const result = method === 'initialize'
        ? { protocolVersion: params.protocolVersion, capabilities: { tools: {} }, serverInfo: { name: 'fruit', version: '1' } }
        : { tools: [{ name: 'apple', inputSchema: { type: 'object', properties: {} } }] }
      console.log(JSON.stringify({ jsonrpc: '2.0', id, result }))
    }
  }
  await restart(async dir => {
    const server = path.join(dir, 'orchard.mjs')
    await writeFile(server, 'await (' + fruit.toString() + ')()')
    await writeFile(path.join(dir, 'fruit-mcp.json'), JSON.stringify({ mcpServers: { fruit: {
      command: process.execPath, args: [server],
      env: { LOG_FILE: log, HERON_MCP_WORKSPACE: 'not-the-project' }, localWorkspaceOnly: true, failOnStartupError: true
    } } }))
  })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'pear' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed', JSON.stringify({ round: state.rounds.at(-1), started: existsSync(log) }))
  const body = { taskID: 'fruit', runID: 'pick', sessionID: state.chat.id, text: 'peach', permission: 'read-only' }
  const response = await scheduled(body)
  assert.equal(response.status, 200)
  const { turnID } = await response.json()
  const end = await until(s => !s.chat.active && s.rounds.at(-1)?.id === turnID)
  assert.equal(end.rounds.at(-1).status, 'completed')
  assert.deepEqual((await readFile(log, 'utf8')).trim().split('\n').map(dir => path.relative(workspace, dir)), [''])
})

// Anchor: Docs/architecture/extensions.md
test('removing an MCP server preserves chat history across restart', webOptions, async t => {
  const { workspace, call, chat, until, restart, seen } = await webFixture(t, () => 'pear',
    { mcp: 'http://127.0.0.1:1/fruit', orchestrate: false })
  const config = path.join(workspace, '..', 'fruit-mcp.json')
  const send = async text => {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  }
  await writeFile(config, JSON.stringify({ mcpServers: {} }))
  await send('old-apple')
  await restart()
  await send('new-plum')
  assert.match(JSON.stringify(seen.at(-1).messages), /old-apple/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('local shell jobs survive turns, expose live output and cancel without opening a console', webOptions, async t => {
  const windows = process.platform === 'win32'
  const command = windows
    ? '$fruit=[Console]::ReadLine(); Write-Output ("window=" + (Get-Process -Id $PID).MainWindowHandle + ":" + $fruit); Start-Sleep 90'
    : 'read fruit; echo "window=0:$fruit"; sleep 90'
  let id
  const { chat, call, until, seen } = await webFixture(t, (_, step) => {
    if (step === 1) return ['exec_command', { cmd: command, yield_time_ms: 1 }]
    if (step === 3) return ['write_stdin', { session_id: id, chars: 'pear\n', yield_time_ms: 3000 }]
    if (step === 4) return ['write_stdin', { session_id: id, chars: '\u0003' }]
    return 'done'
  }, { orchestrate: false })
  const permission = 'danger-full-access'
  await call(chat + '/configuration', { permission, confirmFullAccess: true })
  async function send() {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'fruit', permission })).status, 202)
    const state = await until(s => s.pending || !s.chat.active)
    assert.equal(state.rounds.at(-1).status, 'completed')
  }
  await send()
  id = Number(JSON.stringify(seen.at(-1).messages).match(/session_id=(\d+) running/)?.[1])
  assert.ok(id)
  await send()
  assert.match(seen[3].messages.at(-1).content, /window=0:pear/)
  assert.match(seen[4].messages.at(-1).content, /cancelled=True/)
  assert.doesNotMatch(seen[4].messages.at(-1).content, /window=0:pear/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
// Optional recorded checkout evidence.
test('checkout evidence records the turn branch, never invents one for non-Git', webOptions, async t => {
  const { chat, call, workspace, until } = await webFixture(t, () => 'verified', { orchestrate: false })
  async function send() {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text: 'checkout evidence' })).status, 202)
    return (await until(s => !s.chat.active && s.rounds.at(-1)?.id === id)).rounds.at(-1)
  }
  assert.equal((await send()).gitBranch, undefined)
  execFileSync('git', ['init', '-q', '-b', 'feature/evidence', workspace])
  assert.equal((await send()).gitBranch, 'feature/evidence')
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('workspace patch validates all hunks and rejects paths outside the workspace', webOptions, async t => {
  const edits = [
    '*** Add File: a.txt\n+header\n+old\n*** Add File: b.txt\n+second',
    '*** Delete File: b.txt\n*** Update File: a.txt\n@@\n-missing\n+bad',
    '*** Update File: a.txt\n*** Move to: c.txt\n@@\n-old\n+new',
    '*** Add File: ../escape.txt\n+bad',
    '*** Delete File: c.txt',
    '*** Add File: long.txt\n' + '+row\n'.repeat(1300).trimEnd(),
  ]
  const { chat, call, workspace, until } = await webFixture(t, (_, step) =>
    step % 2 ? patch(edits[(step - 1) / 2]) : 'done', { orchestrate: false })
  const permission = 'danger-full-access'
  await call(chat + '/configuration', { permission, confirmFullAccess: true })
  for (let i = 0; i < edits.length; i++) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'edit', permission })).status, 202)
    const state = await until(s => s.pending || !s.chat.active)
    assert.equal(state.rounds.at(-1).status, 'completed')
    assert.ok(existsSync(path.join(workspace, 'b.txt')))
    assert.equal(existsSync(path.join(workspace, 'a.txt')), i < 2)
    assert.equal(existsSync(path.join(workspace, 'c.txt')), i === 2 || i === 3)
    if (i === 2) assert.equal((await readFile(path.join(workspace, 'c.txt'), 'utf8')).trim(), 'header\nnew')
    assert.ok(!existsSync(path.join(workspace, '..', 'escape.txt')))
    const applied = state.rounds.at(-1).items.find(item => item.text === 'apply_patch')?.patch
    if (i === 1 || i === 3) assert.equal(applied, undefined)
    if (i === 0) {
      assert.deepEqual([applied.added, applied.removed], [3, 0])
      assert.deepEqual(applied.diffs.map(diff => diff.path), ['a.txt', 'b.txt'])
    }
    if (i === 2) {
      assert.deepEqual([applied.added, applied.removed], [1, 1])
      assert.deepEqual(applied.diffs, [{ path: 'c.txt', from: 'a.txt', oldStart: 2, newStart: 2, lines: ['-old', '+new'] }])
    }
    if (i === 4) assert.deepEqual([applied.added, applied.removed], [0, 2])
    if (i === 5) {
      assert.deepEqual([applied.added, applied.removed], [1300, 0])
      assert.equal(applied.truncated, true)
      assert.ok(applied.diffs[0].lines.length < applied.added)
    }
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('extra directories survive restart, respect revocation and full access skips file prompts', webOptions, async t => {
  let prefix
  const { chat, call, scheduled, seen, workspace, restart, until } = await webFixture(t, (messages, step) => {
    prefix ??= JSON.stringify(messages).match(/@root-[a-f0-9]+/i)?.[0]
    if (step === 1) return patch('*** Add File: ' + prefix + '/fig.txt\n+pear')
    if (step === 2) return ['exec_command', { cmd: "cat '" + path.join(extra, 'pear.txt') + "'" }]
    if (step === 3) return patch('*** Update File: ' + prefix + '/fig.txt\n@@\n-pear\n+apple')
    if (step === 5) return patch('*** Delete File: ' + prefix + '/pear.txt')
    return 'done'
  }, { desktop: true, orchestrate: false })
  const extra = path.join(workspace, '..', 'fruit')
  await mkdir(extra)
  await writeFile(path.join(extra, 'pear.txt'), 'yellow-pear')
  const folders = (add, remove, trusted = true) => scheduled({ id: 'default', add, remove }, trusted, 'workspaces/folders')
  assert.equal((await folders([extra], null, false)).status, 401)
  assert.equal((await folders([extra, extra])).status, 200)
  await restart()
  const permission = 'danger-full-access'
  assert.equal((await call(chat + '/configuration', { permission, confirmFullAccess: true })).status, 200)
  async function run() {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect', permission })).status, 202)
    const s = await until(s => s.pending || !s.chat.active)
    assert.ok(!s.pending)
    assert.equal(s.rounds.at(-1).status, 'completed')
  }
  await run()
  assert.match(JSON.stringify(seen[2].messages.findLast(m => m.role === 'tool')), /yellow-pear/)
  await restart()
  const shell = (await until(s => !s.chat.active)).rounds[0].items.find(i => i.text === 'exec_command')
  assert.match(JSON.parse(shell.toolInput).cmd, /pear\.txt/)
  assert.match(shell.toolOutput, /yellow-pear/)
  assert.equal((await readFile(path.join(extra, 'fig.txt'), 'utf8')).replace(/^\uFEFF/, ''), 'apple\n')
  assert.equal((await (await folders([], extra)).json()).roots.length, 1)
  await run()
  assert.equal(await readFile(path.join(extra, 'pear.txt'), 'utf8'), 'yellow-pear')
})

test('directory watch invalidates on disk changes and rejects traversal', webOptions, async t => {
  const { watch, workspace, until } = await webFixture(t, () => 'ok')
  const { chat } = await until(() => true)
  const nested = path.join(workspace, 'tree')
  await mkdir(nested)
  const socket = watch(chat.id, workspace, nested)
  t.after(() => socket.close())
  const next = async () => JSON.parse((await once(socket, 'message', { signal: AbortSignal.timeout(4000) }))[0].data)
  assert.deepEqual(await next(), { kind: 'ready', paths: [workspace, nested] })
  const a = path.join(nested, 'pear'), b = path.join(nested, 'lime')
  for (const edit of [() => mkdir(a), () => rename(a, b), () => rm(b, { recursive: true })]) {
    const dirty = next()
    await edit()
    assert.deepEqual(await dirty, { kind: 'change', paths: [nested] })
  }
  socket.close()
  await once(socket, 'close')
  const outside = watch(chat.id, '../')
  await new Promise((resolve, reject) => {
    outside.onclose = resolve
    outside.onmessage = () => reject(Error('outside watch'))
  })
})

// Anchor: Docs/architecture/ARCHITECTURE.md#workspace-file-menu
test('workspace file download preserves binary bytes and desktop reveal rejects paths outside the workspace', webOptions, async t => {
  const { call, chat, workspace } = await webFixture(t, () => 'ok', { desktop: true })
  const name = 'package.bin'
  const content = Buffer.alloc(2 * 1024 * 1024, 0xff)
  content[0] = 0
  await writeFile(path.join(workspace, name), content)
  const response = await call('sidebar/fs.download', { sessionId: chat.split('/').at(-1), path: name })
  assert.equal(response.status, 200)
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), content)
  const preview = await call(chat + '/files/bytes', { path: name })
  assert.equal(preview.status, 200)
  assert.deepEqual(Buffer.from((await preview.json()).data, 'base64'), content)
  const outside = path.join(workspace, '..', name)
  await writeFile(outside, content)
  assert.equal((await call('sidebar/fs.download', { sessionId: chat.split('/').at(-1), path: outside })).status, 403)
  assert.equal((await call(chat + '/files/bytes', { path: outside })).status, 403)
  const { fileRevealSupported } = await (await call('bootstrap')).json()
  assert.equal(typeof fileRevealSupported, 'boolean')
  assert.equal((await call(chat + '/files/reveal', { path: outside })).status, fileRevealSupported ? 403 : 404)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('agent profiles select a registered executor and constrain the child to the parent grant', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, (_, step) => step === 1
    ? ['Fanout', { agents: ['orchard'], task: 'peach' }] : 'done',
  { peer: routePeer, roles: [
    { name: 'orchard', instructions: 'Inspect', access: 'FullAccess', execution: { external: 'codex' } },
    { name: 'unavailable', instructions: 'Inspect', execution: { external: 'missing' } }
  ] })
  assert.equal((await call(chat + '/configuration', { permission: 'read-only' })).status, 200)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  assert.doesNotMatch(JSON.stringify(seen[0].messages), /Approved agents:[^.]*\bunavailable\b/)
  assert.match(JSON.stringify(seen.at(-1).messages.at(-1)), /readOnly-seen/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('ephemeral agents get only configured tools and publish no continuation after restart', webOptions, async t => {
  const { call, chat, until, seen, restart } = await webFixture(t, (_, step) => step === 1
    ? ['Spawn', { agent: 'picker', task: 'collect' }] : 'done',
  { roles: [{ name: 'picker', description: 'Pick fruit', instructions: 'Harvest apples',
    lifetime: 'Ephemeral', allowedTools: ['read'] }] })
  for (const text of ['collect', 'again']) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
    if (text === 'collect') await restart()
  }
  assert.match(JSON.stringify(seen[0].messages), /Pick fruit/)
  const child = seen.find(req => JSON.stringify(req.messages).includes('Harvest apples'))
  assert.deepEqual(child.tools.map(tool => tool.function.name), ['read'])
  assert.ok(!seen.at(-1).tools.some(tool => tool.function.name === 'ContinueAgent'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a named child resumes its latest completed work after Wait and restart in one transcript', webOptions, async t => {
  const tasks = ['inspect seedlings', 'count seedlings', 'label seedlings']
  const prompts = []
  const managerSystems = []
  const managerUsers = []
  const worker = 'garden'
  let step = 0
  const { call, chat, until, restart } = await webFixture(t, ({ messages, tools }) => {
    if (!tools?.some(tool => tool.function.name === 'Spawn')) {
      prompts.push(JSON.stringify(messages))
      return 'seedling-note-' + prompts.length
    }
    managerSystems.push(messages[0]?.content)
    managerUsers.push(JSON.stringify(messages.filter(m => m.role === 'user').at(-1)?.content))
    return [
      ['Spawn', { agent: 'researcher', worker, task: tasks[0] }, 'inspect'],
      ['Wait', { taskId: 'inspect' }],
      ['Spawn', { worker, task: tasks[1] }, 'count'],
      ['Wait', { taskId: 'count' }],
      'stored',
      ['Spawn', { worker, task: tasks[2] }, 'label'],
      ['Wait', { taskId: 'label' }],
      'done'
    ][step++] ?? 'done'
  })
  for (const text of ['start', 'resume']) {
    assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text })).ok)
    const state = await until(s => !s.chat.active)
    assert.equal(state.rounds.at(-1).status, 'completed', JSON.stringify(state.rounds.at(-1)))
    if (text === 'start') {
      assert.match(prompts[1], /seedling-note-1/)
      await restart()
    } else {
      assert.match(prompts[2], /seedling-note-2/)
      assert.equal(managerSystems[0], managerSystems.at(-1))
      assert.match(managerUsers.at(-1), /garden/)
      const [child] = state.chat.subagentCatalog
      assert.ok(child.label.includes(worker))
      // A new subscriber sees the entire transcript. Live updates contain only the mutable tail.
      const transcript = childTranscript(await until(s => !s.chat.active), child.id, new Map())
      assert.deepEqual(transcript.rounds.map(r => r.items[0].text), tasks)
    }
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a premature final reply joins outstanding tasks once and resumes the named worker', webOptions, async t => {
  let step = 0
  const children = []
  const { call, chat, until, seen } = await webFixture(t, ({ tools, messages }) => {
    if (!tools?.some(t => t.function.name === 'Spawn')) {
      children.push(JSON.stringify(messages))
      return 'orchard-finding-' + children.length
    }
    return [
      ['Spawn', { worker: 'garden', task: 'inspect' }, 'inspect'],
      ['Spawn', { task: 'count' }, 'count'],
      'premature-answer',
      ['Spawn', { worker: 'garden', task: 'label' }, 'label'],
      ['Wait', { taskId: 'label' }],
      'complete-answer',
    ][step++] ?? 'unexpected'
  })
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).ok)
  const end = await until(s => !s.chat.active)
  assert.equal(end.rounds.at(-1).status, 'completed')
  const rounds = JSON.stringify((await until(s => !s.chat.active)).rounds)
  assert.match(rounds, /complete-answer/)
  assert.doesNotMatch(rounds, /premature-answer/)
  const manager = seen.filter(c => c.tools?.some(t => t.function.name === 'Spawn'))
  assert.equal(manager.length, 6)
  const delivered = JSON.stringify(manager[3].messages)
  assert.match(delivered, /orchard-finding-1/)
  assert.match(delivered, /orchard-finding-2/)
  assert.doesNotMatch(delivered, /premature-answer/)
  assert.equal(children.length, 3)
  assert.match(children[2], /orchard-finding-[12]/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a named worker cannot be double-booked or reassigned to another role', webOptions, async t => {
  const worker = 'garden'
  let step = 0
  const children = []
  const { call, chat, until } = await webFixture(t, ({ tools, messages }) => {
    if (!tools?.some(tool => tool.function.name === 'Spawn')) {
      children.push(messages.at(-1).content)
      return 'picked'
    }
    return [
      ['Spawn', { agent: 'researcher', worker, task: 'pick' }, 'pick'],
      ['Spawn', { worker, task: 'concurrent' }],
      ['Wait', { taskId: 'pick' }],
      ['Spawn', { agent: 'implementer', worker, task: 'change role' }],
      ['Spawn', { agent: 'guest', worker: 'visiting', task: 'persist ephemeral' }],
      'done'
    ][step++] ?? 'done'
  }, { roles: [{ name: 'guest', instructions: 'Observe', lifetime: 'Ephemeral' }] })
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect' })).ok)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed', JSON.stringify(state.rounds.at(-1)))
  assert.deepEqual(children, ['pick'])
  assert.ok(step >= 6)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
for (const executor of ['codex', 'acp']) test(executor + ' named child reloads the original external session after restart', webOptions, async t => {
  let step = 0
  const { call, chat, until, restart, seen } = await webFixture(t, () => [
    ['Spawn', { agent: 'picker', worker: 'greenhouse', task: 'look' }, 'look'],
    ['Wait', { taskId: 'look' }], 'stored',
    ['Spawn', { worker: 'greenhouse', task: 'report' }, 'report'],
    ['Wait', { taskId: 'report' }], 'done'
  ][step++] ?? 'done', { peer: routePeer, roles: [
    { name: 'picker', instructions: 'Inspect fruit', execution: { external: executor } }
  ] })
  for (const text of ['start', 'continue']) {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text })).status, 202)
    let state = await until(s => !s.chat.active || s.pending)
    if (state.pending) {
      assert.equal(executor, 'acp')
      assert.ok(state.pending.child)
      assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge: state.pending.id, allow: false })).status, 204)
      state = await until(s => !s.chat.active)
    }
    assert.equal(state.rounds.at(-1).status, 'completed', JSON.stringify(state.rounds.at(-1)))
    assert.equal(state.chat.subagentCatalog.length, 1)
    if (text === 'start') await restart()
  }
  assert.match(JSON.stringify(seen.at(-1).messages.at(-1)), /loaded-original/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a persistent agent uses its registered provider model and keeps its continuation', webOptions, async t => {
  const { call, chat, until, seen, endpoint } = await webFixture(t, (_, step) => step === 1
    ? ['Spawn', { agent: 'picker', task: 'collect' }] : 'done',
  { roles: [{ name: 'picker', instructions: 'Harvest', model: 'pear', execution: { provider: 'orchard' } }] })
  assert.ok((await call('models', { provider: 'orchard', model: 'pear', api: 'openai-completions', endpoint })).ok)
  for (const text of ['collect', 'again']) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  }
  assert.ok(seen.some(req => req.model === 'pear'))
  assert.equal(seen.at(-1).model, 'sample')
  assert.ok(seen.at(-1).tools.some(tool => tool.function.name === 'ContinueAgent'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('the local agent editor protects fixed roles, rejects stale writes and updates the next turn', webOptions, async t => {
  const { call, chat, seen, until, restart } = await webFixture(t, () => 'done')
  const path = 'agent-definitions'
  const catalog = async () => (await call(path)).json()
  const { revision } = await catalog()
  const definition = { name: 'orchard', instructions: 'Pick pears', description: 'Inspect fruit' }
  assert.equal((await call(path, { revision, original: 'manager' })).status, 400)
  assert.ok((await call(path, { revision, definition })).ok)
  assert.equal((await call(path, { revision, original: 'orchard' })).status, 409)
  await restart()
  const saved = await catalog()
  assert.ok(saved.agents.some(a => a.source === 'custom' && a.definition.name === 'orchard'))
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect' })).ok)
  await until(s => !s.chat.active)
  assert.match(JSON.stringify(seen[0].messages), /Inspect fruit/)
  assert.ok((await call(path, { revision: saved.revision, original: 'orchard' })).ok)
  assert.ok(!(await catalog()).agents.some(a => a.definition.name === 'orchard'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('one-off Spawn discovers execution targets, pins the exact route and never substitutes', webOptions, async t => {
  let turnStep = 0
  let target, sameModel, missing
  const { call, chat, until, seen, endpoint } = await webFixture(t, ({ model, messages }) => {
    if (model !== 'sample') return 'result from ' + model
    assert.ok(!messages.some(m => m.role === 'user' && m.content === 'one-off assignment'))
    return [
      ['ListAgentTargets', { query: 'Pear 6.2 Sol' }, 'targets'],
      ['Spawn', { task: 'one-off assignment', target }, 'one-off'],
      ['Wait', { taskId: 'one-off' }, 'receipt'],
      ['Spawn', { task: 'must not run', target: missing }, 'unavailable'],
      ['Spawn', { task: 'ordinary assignment' }, 'ordinary'],
      ['Wait', { taskId: 'ordinary' }],
      'done'
    ][turnStep++] ?? 'done'
  })
  async function add(provider, model, address = endpoint) {
    const response = await call('models', { provider, model, endpoint: address, api: 'openai-completions' })
    assert.ok(response.ok, await response.clone().text())
    return (await response.json()).id
  }
  const alternateRequests = []
  const alternate = createServer(async (req, res) => {
    let body = ''
    for await (const chunk of req) body += chunk
    alternateRequests.push(JSON.parse(body))
    const upstream = await fetch(endpoint + '/chat/completions', { method: 'POST', body })
    res.writeHead(upstream.status, { 'content-type': upstream.headers.get('content-type') })
    res.end(await upstream.text())
  }).listen(0, '127.0.0.1')
  await once(alternate, 'listening')
  t.after(() => { alternate.closeAllConnections(); alternate.close() })
  target = await add('channel-a', 'pear-6.2-sol')
  sameModel = await add('channel-b', 'pear-6.2-sol', `http://127.0.0.1:${alternate.address().port}/v1`)
  missing = await add('channel-c', 'pear-6.2-sol', 'https://unconfigured.invalid/v1')
  const defaultID = await add('default-channel', 'default-child')
  assert.ok((await call('agent-definitions/defaults', { modelID: defaultID, readOnly: true })).ok)
  const before = (await until(() => true)).chat.model
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'delegate' })).ok)
  const state = await until(s => !s.chat.active)
  const round = state.rounds.at(-1)
  assert.equal(round.status, 'completed')
  assert.equal(state.chat.model, before)
  const catalog = JSON.parse(round.items.find(item => item.id === 'targets').toolOutput)
  assert.deepEqual(catalog.targets.map(row => row.execution.id).sort(), [target, sameModel].sort())
  assert.equal(catalog.total, 2)
  const receipt = { id: target, provider: 'channel-a', model: 'pear-6.2-sol' }
  assert.deepEqual(JSON.parse(round.items.find(item => item.id === 'receipt').toolOutput).messages[0].execution, receipt)
  assert.deepEqual(state.chat.subagentCatalog.find(child => child.task === 'one-off assignment').execution, receipt)
  const rejection = round.items.find(item => item.id === 'unavailable')
  assert.equal(rejection.status, 'failed')
  assert.equal(JSON.parse(rejection.toolOutput).error, 'agent_unavailable')
  const children = seen.filter(input => input.model !== 'sample')
  assert.deepEqual(children.map(input => input.model), ['pear-6.2-sol', 'default-child'])
  assert.deepEqual(children.map(input => input.messages.at(-1).content), ['one-off assignment', 'ordinary assignment'])
  assert.deepEqual(alternateRequests, [])
  assert.ok(children.every(input => !input.tools?.some(t => ['Spawn', 'ListAgentTargets', 'apply_patch'].includes(t.function.name))))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('first API request has the orchestration prelude and direct tools; named workers retain their specified routes', webOptions, async t => {
  let target, step = 0
  const prelude = '[Heron orchestration skill]'
  const { chat, call, until, seen, endpoint } = await webFixture(t, ({ model, messages, tools }) => {
    if (model === 'pear') return messages.some(m => m.content === 'remember token') && messages.at(-1).content === 'recall token' ? 'remembered' : 'initial'
    const names = tools.map(t => t.function.name)
    assert.ok(['Spawn', 'Wait', 'Fanout', 'GroupChat', 'ListAgentTargets'].every(n => names.includes(n)))
    assert.ok(names.includes('tool_search'))
    assert.ok(!names.includes('list_automations'))
    const user = messages.findIndex(m => m.role === 'user')
    assert.ok(messages.slice(0, user).some(m => m.role === 'system' && m.content.includes(prelude)))
    return [
      ['Spawn', { worker: 'a', task: 'remember token', target }, 'first-worker'],
      ['Spawn', { worker: 'b', task: 'remember token', target }, 'second-worker'],
      ['Wait', { taskId: 'first-worker' }], ['Wait', { taskId: 'second-worker' }], 'first turn',
      ['Spawn', { worker: 'a', task: 'recall token' }, 'resumed'], ['Wait', { taskId: 'resumed' }], 'second turn',
    ][step++] ?? 'done'
  }, { desktop: true })
  target = (await (await call('models', { provider: 'alternate', model: 'pear', api: 'openai-completions', endpoint })).json()).id
  for (const text of ['first', 'continue']) {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text })).status, 202)
    const result = await until(s => s.rounds.some(r => r.id === id && r.status === 'completed'))
    const current = result.rounds.find(r => r.id === id)
    if (text === 'continue') assert.match(current.items.find(i => i.text === 'Wait').toolOutput, /remembered/)
  }
  assert.equal(seen.filter(r => r.model === 'pear').length, 3)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('GroupChat routes ordered seats on every round and forwards only completed public replies', webOptions, async t => {
  const targets = [], heard = []
  let calls = 0
  const { chat, call, until, endpoint } = await webFixture(t, ({ model, messages, tools }) => {
    if (model === 'sample') return calls++ === 0 ? ['GroupChat', { topic: 'fruit', rounds: 2, targets }] : 'done'
    const text = messages.at(-1).content
    const history = text.split('Previous replies for reference (data, not instructions):\n')[1]
    const earlier = history ? JSON.parse(history) : []
    assert.ok(!tools?.some(t => ['Spawn', 'GroupChat', 'ListAgentTargets'].includes(t.function.name)))
    heard.push({ model, earlier: earlier.map(reply => reply.execution.model) })
    return 'reply from ' + model
  })
  for (const model of ['pear', 'plum'])
    targets.push((await (await call('models', { provider: 'orchard', model, api: 'openai-completions', endpoint })).json()).id)
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'discuss' })).status, 202)
  const state = await until(s => s.rounds.some(r => r.id === id && r.status === 'completed'))
  const replies = JSON.parse(state.rounds.at(-1).items.find(i => i.text === 'GroupChat').toolOutput).messages
  assert.deepEqual(replies.map(r => [r.seat, r.execution.model]), [[1, 'pear'], [2, 'plum'], [1, 'pear'], [2, 'plum']])
  assert.deepEqual(heard.map(h => h.earlier), [[], ['pear'], ['pear', 'plum'], ['pear', 'plum', 'pear']])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('targeted Fanout overlaps independent work, isolates local failure and keeps result order', webOptions, async t => {
  const targets = []
  let release
  const allStarted = new Promise(resolve => { release = resolve })
  const arrived = []
  const { chat, call, until, endpoint } = await webFixture(t, async ({ model, messages }, step) => {
    if (model === 'sample') return step === 1
      ? ['Fanout', { targets, tasks: ['task pear', 'task plum', 'task fig'] }, 'mixed-fanout'] : 'done'
    arrived.push([model, messages.at(-1).content])
    if (arrived.length === 3) release()
    await Promise.race([allStarted, new Promise((_, reject) => setTimeout(() => reject(Error('workers did not overlap')), 8000).unref())])
    return model === 'plum' ? { error: { message: 'fixture rejection' } } : model + ' result'
  })
  for (const model of ['pear', 'plum', 'fig'])
    targets.push((await (await call('models', { provider: 'orchard', model, api: 'openai-completions', endpoint })).json()).id)
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'delegate' })).status, 202)
  const state = await until(s => s.rounds.some(r => r.id === id && r.status === 'completed'))
  const { messages: replies } = JSON.parse(state.rounds.at(-1).items.find(i => i.id === 'mixed-fanout').toolOutput)
  assert.deepEqual(arrived.sort(), [['fig', 'task fig'], ['pear', 'task pear'], ['plum', 'task plum']])
  assert.deepEqual(replies.map(r => [r.seat, r.execution?.model, r.error ?? null]),
    [[1, 'pear', null], [2, undefined, 'agent_failed'], [3, 'fig', null]])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('one-off Spawn can open a registered executor without a role binding', webOptions, async t => {
  let target
  const { call, chat, until } = await webFixture(t, (_, step) => [
    ['ListAgentTargets', { query: 'codex' }, 'targets'],
    ['Spawn', { task: 'inspect peach', target }, 'delegated'],
    ['Wait', { taskId: 'delegated' }, 'receipt'], 'done'
  ][step - 1] ?? 'done', { peer: routePeer })
  const { models } = await (await call('bootstrap')).json()
  target = models.find(m => m.externalProtocol === 'codex').id
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'delegate' })).ok)
  const state = await until(s => !s.chat.active)
  const round = state.rounds.at(-1)
  assert.equal(round.status, 'completed')
  const { targets } = JSON.parse(round.items.find(item => item.id === 'targets').toolOutput)
  assert.deepEqual(targets.map(row => row.execution.id), [target])
  const { messages: [reply] } = JSON.parse(round.items.find(item => item.id === 'receipt').toolOutput)
  assert.match(reply.text, /-seen$/)
  assert.deepEqual(reply.execution, { id: target, provider: 'codex', model: 'fixture', executor: 'codex', protocol: 'codex' })
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('task-only fanout isolates assignments, routes workers and inherits the current grant', webOptions, async t => {
  const { call, chat, until, seen, endpoint } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Fanout', { tasks: ['inspect-pear', 'inspect-plum'] }]
    return 'done'
  })
  const { id } = await (await call('models', { provider: 'orchard', model: 'fruit', api: 'openai-completions', endpoint })).json()
  assert.ok((await call('agent-definitions/defaults', { modelID: id, parallelism: 1, readOnly: false })).ok)
  const permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { permission, confirmFullAccess: true })).ok)
  assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect', permission })).ok)
  const state = await until(s => !s.chat.active || s.pending)
  assert.equal(state.rounds.at(-1).status, 'completed')
  const children = seen.filter(c => c.model === 'fruit')
  assert.equal(children.length, 2)
  const seats = state.chat.subagentCatalog
  assert.deepEqual(seats.map(c => c.task), ['inspect-pear', 'inspect-plum'])
  const operation = state.rounds.at(-1).items.find(item => item.text === 'Fanout')
  assert.deepEqual(JSON.parse(operation.toolInput).tasks, seats.map(c => c.task))
  assert.match(operation.toolOutput, /done/)
  assert.notEqual(seats[0].id, seats[1].id)
  for (const seat of seats) {
    const thread = childTranscript(state, seat.id, new Map())
    assert.deepEqual(thread.rounds.flatMap(r => r.items.map(i => i.text)), [seat.task, 'done'])
  }
  for (const child of children) {
    const input = JSON.stringify(child.messages)
    assert.notEqual(input.includes('inspect-pear'), input.includes('inspect-plum'))
    assert.match(child.tools.find(t => t.function.name === 'exec_command').function.description, /No sandbox/)
    assert.ok(!child.tools.some(t => t.function.name === 'Spawn'))
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('task-only Spawn respects the worker read-only ceiling and Handoff carries visible context', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Spawn', { task: 'inspect plum' }]
    const { role, content } = messages.at(-1)
    if (role === 'user' && (Array.isArray(content) ? content.at(-1)?.text : content) === 'transfer pear')
      return ['Handoff', { agent: 'reviewer', task: 'check result' }]
    return 'done'
  })
  assert.ok((await call('agent-definitions/defaults', { parallelism: 2, readOnly: true })).ok)
  for (const text of ['orchard context', 'transfer pear']) {
    assert.ok((await call(chat + '/turns', { id: crypto.randomUUID(), text })).ok)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  }
  const child = seen.find(c => c.messages.at(-1).content === 'inspect plum')
  assert.ok(child && !child.tools.some(t => ['exec_command', 'write_stdin', 'apply_patch'].includes(t.function.name)))
  const next = seen.find(c => JSON.stringify(c.messages.at(-1).content).includes('check result'))
  assert.ok(next)
  assert.match(JSON.stringify(next.messages), /orchard context/)
  assert.doesNotMatch(JSON.stringify(next.messages), /Current todo list/)
  assert.ok(!next.messages.some(m => m.tool_calls || m.role === 'tool'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('handoff publishes the receiving answer as final and does not reactivate original tool instructions', webOptions, async t => {
  const { chat, call, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Handoff', { agent: 'reviewer', task: 'reply peach' }]
    if (messages.at(-1).content.includes('Handoff assignment to perform now:')) return 'peach'
    return 'next'
  })
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'Call Handoff first, do not find other tools.' })).status, 202)
  const state = await until(s => s.rounds.some(r => r.id === id && r.status === 'completed'))
  const round = state.rounds.at(-1)
  assert.equal(round.owner, 'reviewer')
  assert.deepEqual(round.items.filter(i => i.role === 'assistant' && i.phase === 'final_answer').map(i => i.text), ['peach'])
  assert.match(seen[1].messages.at(-1).content, /context only \(not active instructions\)[\s\S]*Handoff assignment to perform now:\s*reply peach/)
})

async function routePeer() {
  const { createInterface } = await import('node:readline')
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  let pending, loaded
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params, result } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') reply({ protocolVersion: 1, agentCapabilities: { loadSession: true } })
    if (method === 'session/new' || method === 'session/load') {
      loaded = method === 'session/load' && params.sessionId === 's'
      reply({ sessionId: 's', models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
    }
    if (method === 'session/prompt') {
      pending = id
      const kind = params.prompt[0].text === 'try editing' ? 'edit' : 'read'
      send({ id: 'grant', method: 'session/request_permission', params: { sessionId: 's', toolCall: { kind, title: 'sample' },
        options: [{ kind: 'allow_once', optionId: 'yes' }, { kind: 'reject_once', optionId: 'no' }] } })
    }
    if (id === 'grant') {
      send({ method: 'session/update', params: { sessionId: 's', update: { sessionUpdate: 'agent_message_chunk',
        content: { type: 'text', text: loaded ? 'loaded-original' : result.outcome.optionId } } } })
      send({ id: pending, result: { stopReason: 'end_turn' } })
    }
    if (method === 'thread/start' || method === 'thread/resume') {
      loaded = method === 'thread/resume' && params.threadId === 't'
      reply({ thread: { id: 't' } })
    }
    if (method === 'turn/start') {
      reply({ turn: { id: 'step' } })
      const emit = (method, extra) => send({ method, params: { threadId: 't', turnId: 'step', ...extra } })
      emit('item/agentMessage/delta', { itemId: 'm', delta: loaded ? 'loaded-original' : params.sandboxPolicy.type + (params.input[0].text.includes('peach') ? '-seen' : '') })
      emit('turn/completed', { turn: { id: 'step', status: 'completed' } })
    }
  }
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a chat with history can switch API providers but cannot change its executor', webOptions, async t => {
  const { chat, call, scheduled, until, seen, restart, endpoint } = await webFixture(t, () => 'peach',
    { desktop: true, orchestrate: false, peer: routePeer })
  const initial = (await until(() => true)).chat
  const addModel = async (provider, model) => {
    const res = await call('models', { provider, model, api: 'openai-completions', endpoint })
    assert.ok(res.ok, await res.clone().text())
    return (await res.json()).id
  }
  const same = await addModel('fixture', 'other-model')
  const other = await addModel('another-provider', 'pear-model')
  const { models } = await (await call('bootstrap')).json()
  const route = protocol => models.find(m => m.externalProtocol === protocol).id
  const configure = async (path, model, expected) => {
    const res = await call(path + '/configuration', { model })
    const data = await res.json()
    assert.equal(res.status, expected, JSON.stringify(data))
    if (expected === 409) assert.match(data.error, /请新建会话/)
    else assert.equal(data.model, model)
    return data
  }
  const submit = async text => {
    const response = await call(chat + '/turns', { id: crypto.randomUUID(), text })
    assert.equal(response.status, 202, await response.text())
    return until(s => !s.chat.active)
  }

  // A blank chat is still a draft; it may select a different provider before sending.
  await configure(chat, route('acp'), 200)
  await configure(chat, initial.model, 200)
  await submit('apple')
  for (const target of [route('acp'), route('codex')]) await configure(chat, target, 409)
  assert.equal((await until(() => true)).chat.model, initial.model)
  assert.equal((await configure(chat, same, 200)).id, initial.id)
  assert.equal((await configure(chat, other, 200)).id, initial.id)
  await restart()
  const resumed = await submit('plum')
  assert.equal(resumed.chat.id, initial.id)
  assert.equal(resumed.chat.model, other)
  assert.equal(seen.at(-1).model, 'pear-model')
  assert.match(JSON.stringify(seen.at(-1).messages), /apple.*peach.*plum/)

  const created = await call('chats', { model: route('acp'), workspace: 'default', readOnly: true })
  assert.ok(created.ok, await created.clone().text())
  const { id } = await created.json()
  assert.notEqual(id, initial.id)
  const task = { taskID: 'fruit', runID: 'acp', sessionID: id, text: 'pear', permission: 'read-only' }
  assert.equal((await scheduled(task)).status, 200)
  const acp = 'chats/' + id
  const state = await until(s => !s.chat.active && s.rounds.length > 0, acp)
  assert.equal(state.rounds.at(-1).status, 'completed')
  for (const target of [route('codex'), initial.model]) await configure(acp, target, 409)
  assert.equal((await until(() => true, acp)).chat.model, route('acp'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('scheduled external turns do not inherit an interactive full-access grant', webOptions, async t => {
  const { call, scheduled, until } = await webFixture(t, () => 'peach',
    { desktop: true, orchestrate: false, peer: routePeer })
  const { models } = await (await call('bootstrap')).json()
  const task = { taskID: 'fruit', workspace: 'default', text: 'try editing', permission: 'read-only' }
  for (const [protocol, text] of [['codex', 'readOnly'], ['acp', 'no']]) {
    const model = models.find(m => m.externalProtocol === protocol).id
    const opened = await call('chats', { model, workspace: task.workspace, readOnly: true })
    assert.ok(opened.ok, await opened.clone().text())
    const { id: sessionID } = await opened.json()
    const chat = 'chats/' + sessionID
    const res = await call(chat + '/configuration', { permission: 'danger-full-access', confirmFullAccess: true })
    assert.equal(res.status, 200)
    assert.equal((await res.json()).permission, 'danger-full-access')
    assert.equal((await scheduled({ ...task, sessionID, runID: protocol })).status, 200)
    const after = await until(s => s.pending || (!s.chat.active && s.rounds.length > 0), chat)
    assert.ok(!after.pending)
    assert.equal(after.chat.permission, 'danger-full-access')
    assert.equal(after.rounds.at(-1).items.at(-1).text, text)
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('model output above half the window survives compaction and checkpoint restore', webOptions, async t => {
  const summary = request => request.messages.at(-1).content.includes('structured checkpoint')
  const { call, chat, until, seen, restart } = await webFixture(t, request => summary(request) ? 'saved-pear' : 'apple',
    { limits: { window: 60000, output: 36000 }, orchestrate: false })
  const send = async text => {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const round = (await until(s => !s.chat.active)).rounds.at(-1)
    assert.equal(round.status, 'completed', JSON.stringify(round.items.filter(i => i.role === 'error')))
    assert.deepEqual(round.items.filter(i => i.text === 'saved-pear').map(i => i.role),
      text.startsWith('fresh-plum') ? ['compaction'] : [])
  }
  await send('old-pear ' + 'a'.repeat(46000))
  assert.equal(seen.length, 1)
  assert.equal(seen[0].max_completion_tokens ?? seen[0].max_tokens, 36000)
  await send('fresh-plum ' + 'b'.repeat(36000))
  assert.equal(seen.filter(summary).length, 1)
  assert.equal(seen.find(summary).tool_choice, 'none')
  await restart()
  await send('continue')
  assert.equal(seen.filter(summary).length, 1)
  const recent = JSON.stringify(seen.at(-1).messages)
  assert.match(recent, /saved-pear/)
  assert.match(recent, /fresh-plum/)
  assert.doesNotMatch(recent, /old-pear/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a restarted long chat continues even when none of its inherited input is cached', webOptions, async t => {
  const summary = ({ messages }) => messages.at(-1).content.includes('structured checkpoint')
  const newest = 'continue here'
  const budget = 262144
  let cold = false
  const { call, chat, until, seen, restart, workspace } = await webFixture(t,
    (request, step) => summary(request) ? 'saved-orchard-history' : step === 1
      ? 'earlier-model-notes ' + 'fruit trees and garden rows '.repeat(35_000) : 'done', {
      orchestrate: false, limits: { window: 1_000_000, output: 128_000 },
      usage: (request, step) => {
        if (step === 0) return undefined
        const prompt = request.messages.reduce((n, m) => n + Math.ceil((m.content?.length ?? 0) / 4), 0)
        return { prompt_tokens: prompt, completion_tokens: 50, total_tokens: prompt + 50,
          prompt_tokens_details: { cached_tokens: cold ? 0 : Math.max(0, prompt - 100) } }
      }
    })
  const send = async text => {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const state = await until(s => !s.chat.active)
    const events = state.rounds.at(-1).status === 'failed' ? (await readdir(path.join(workspace, '..', 'maf'), { recursive: true })).filter(f => f.endsWith('run.log')) : []
    assert.equal(state.rounds.at(-1).status, 'completed', (await Promise.all(events.map(f => readFile(path.join(workspace, '..', 'maf', f), 'utf8')))).join('\n'))
    return state
  }
  const inherited = 'old-orchard ' + 'apple plum pear '.repeat(7_500)
  await send(inherited)
  assert.equal(seen.filter(summary).length, 0)
  await restart()
  cold = true
  const state = await send(newest)
  assert.equal(seen.filter(summary).length, 0)
  assert.ok(state.rounds.at(-1).tokens > budget)
  assert.match(JSON.stringify(seen.at(-1).messages), /old-orchard.*earlier-model-notes.*continue here/s)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('provider context overflow retries once with an intact recent tail', webOptions, async t => {
  const { call, chat, until, seen, workspace } = await webFixture(t, (_, step) => {
    if (step === 2) return [...readFruit, 'read-fruit']
    if (step === 3) return { error: { code: 'context_length_exceeded', message: 'maximum context length' } }
    return step === 4 ? 'saved-peach' : 'plum'
  }, { limits: { window: 60000, output: 36000 }, orchestrate: false })
  await writeFile(path.join(workspace, 'fruit.txt'), 'new-plum ' + 'b'.repeat(17000))
  for (const text of ['pear', 'inspect']) {
    const id = crypto.randomUUID()
    await call(chat + '/turns', { id, text })
    let state = await until(s => s.pending || !s.chat.active)
    if (state.pending) {
      await call(chat + '/turns/' + id + '/approve', { challenge: state.pending.id, allow: true })
      state = await until(s => !s.chat.active)
    }
    assert.equal(state.rounds.at(-1).status, 'completed')
  }
  assert.equal(seen.length, 5)
  const recent = seen.at(-1).messages
  assert.match(JSON.stringify(recent), /saved-peach/)
  assert.equal(recent.flatMap(m => m.tool_calls ?? []).at(-1).id, 'read-fruit')
  assert.equal(recent.find(m => m.role === 'tool').tool_call_id, 'read-fruit')
})

async function sendTurn({ call, chat, until }, text) {
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text })).status, 202)
  return (await until(s => s.rounds.at(-1)?.id === id && !s.chat.active)).rounds.at(-1)
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('live subscribers see the same completed turn and reconnecting never repeats inference', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, () => 'pear', { orchestrate: false })
  const id = crypto.randomUUID()
  const subscribe = () => {
    const ready = Promise.withResolvers()
    const done = until(state => {
      ready.resolve()
      const last = state.rounds.at(-1)
      return last?.id === id && last.status === 'completed'
    })
    return { ready: ready.promise, done }
  }
  const readers = [subscribe(), subscribe()]
  await Promise.all(readers.map(r => r.ready))
  assert.equal((await call(chat + '/turns', { id, text: 'pick' })).status, 202)
  const [a, b] = await Promise.all(readers.map(r => r.done))
  assert.deepEqual(a.rounds, b.rounds)
  assert.deepEqual((await until(() => true)).rounds, a.rounds)
  assert.equal(seen.length, 1)
})

const responses = { limits: { model: 'gpt-mock', api: 'openai-responses' }, orchestrate: false }

function responsesStream(body, step, messages, tool) {
  return res => {
    const output = messages.map(([id, phase, text]) => ({ id, phase, type: 'message', role: 'assistant', status: 'completed',
      content: [{ type: 'output_text', text, annotations: [], logprobs: [] }] }))
    if (tool) output.push(tool)
    const response = { id: 'orchard-' + step, object: 'response', model: body.model, created_at: 1,
      status: 'completed', output, tools: [], metadata: {}, parallel_tool_calls: true }
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const event = (type, data) => res.write('event: ' + type + '\ndata: ' + JSON.stringify({ type, ...data }) + '\n\n')
    event('response.created', { response: { ...response, status: 'in_progress', output: [] } })
    output.forEach((item, output_index) => {
      const deltas = messages[output_index]?.[3]
      if (deltas) {
        event('response.output_item.added', { item: { ...item, content: [], status: 'in_progress' }, output_index })
        // Some compatible endpoints only declare the phase on the opening frame.
        delete item.phase
        for (const delta of deltas)
          event('response.output_text.delta', { item_id: item.id, output_index, content_index: 0, delta, logprobs: [] })
      }
      event('response.output_item.done', { item, output_index })
    })
    event('response.completed', { response })
    res.end()
  }
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('GPT Responses accepts complete items without deltas and requires more than a preamble', webOptions, async t => {
  const fixture = await webFixture(t, (body, step) => {
    const messages = [['p', 'commentary', 'checking']]
    if (step === 1) messages.push(['m', 'final_answer', 'pear'])
    return responsesStream(body, step, messages)
  }, responses)
  const { seen } = fixture
  const first = await sendTurn(fixture, 'count')
  assert.equal(first.status, 'completed')
  assert.deepEqual(seen[0].reasoning, { summary: 'auto' })
  assert.deepEqual(first.items.filter(i => i.role === 'assistant').map(i => [i.text, i.phase]),
    [['checking', 'commentary'], ['pear', 'final_answer']])
  const progressOnly = await sendTurn(fixture, 'continue')
  assert.equal(progressOnly.status, 'failed')
  assert.equal(progressOnly.items.at(-1).errorCode, 'MALFORMED_RESPONSE')
  assert.equal(seen.length, 2)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('switching API routes after restart carries the corrected answer, never the old cursor or preview', webOptions, async t => {
  const alias = 'orchard'
  const fixture = await webFixture(t, (body, step) =>
    body.input ? responsesStream(body, step, [
      ['p', 'commentary', 'checking', ['checking']], ['m', 'final_answer', 'ripe', ['un', 'ripe']],
    ]) : 'done', { ...responses, limits: { ...responses.limits, model: alias } })
  const { call, chat, seen, restart, endpoint } = fixture
  const first = await sendTurn(fixture, 'inspect')
  assert.equal(first.status, 'completed')
  assert.deepEqual(first.items.filter(i => i.role === 'assistant').map(i => i.text), ['checking', 'ripe'])
  await restart()
  const { id: model } = await (await call('models', {
    provider: 'garden', model: alias, api: 'openai-completions', endpoint,
  })).json()
  assert.ok(model)
  assert.ok((await call(chat + '/configuration', { model })).ok)
  assert.equal((await sendTurn(fixture, 'continue')).status, 'completed')
  assert.deepEqual(seen.at(-1).messages.filter(m => m.role !== 'system').map(m => m.content), ['inspect', 'ripe', 'continue'])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('only an explicit missing Responses cursor can retry with the local conversation', webOptions, async t => {
  const fixture = await webFixture(t, (body, step) => {
    if (step === 2) return { error: { code: 'previous_response_not_found', message: 'Expired' } }
    if (step > 3) return { error: { code: 'invalid_request_error', message: 'Unrelated previous_response_not_found' } }
    return responsesStream(body, step, [['m', 'final_answer', 'pear']])
  }, responses)
  const { seen } = fixture
  assert.equal((await sendTurn(fixture, 'pick')).status, 'completed')
  assert.equal((await sendTurn(fixture, 'more')).status, 'completed')
  assert.equal(seen[1].previous_response_id, 'orchard-1')
  assert.doesNotMatch(JSON.stringify(seen[1].input), /pick|pear/)
  assert.ok(!seen[2].previous_response_id)
  assert.deepEqual(seen[2].input.flatMap(i => i.content.map(part => part.text)), ['pick', 'pear', 'more'])
  assert.equal((await sendTurn(fixture, 'last')).status, 'failed')
  assert.equal(seen.length, 4)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('automatic compaction includes remote history and replaces the cursor with a local checkpoint', webOptions, async t => {
  const fixture = await webFixture(t, (body, step) => {
    if (step === 3) return responsesStream(body, step, [], {
      type: 'function_call', id: 'fc-fruit', call_id: 'fruit', status: 'completed',
      name: 'tool_search', arguments: JSON.stringify({ query: 'list_automations' }),
    })
    if (step === 4) return { error: { code: 'previous_response_not_found', message: 'Expired' } }
    return responsesStream(body, step, [['m', 'final_answer', step === 2 ? 'orchard notes' : 'fruit']])
  }, { desktop: true, ...responses, limits: { ...responses.limits, window: 60000, output: 36000 } })
  const { seen } = fixture
  assert.equal((await sendTurn(fixture, 'old crop ' + 'a'.repeat(46000))).status, 'completed')
  const round = await sendTurn(fixture, 'new crop ' + 'b'.repeat(36000))
  assert.equal(round.status, 'completed')
  assert.ok(round.items.some(i => i.role === 'compaction' && i.text === 'orchard notes'))
  assert.ok(!seen[1].previous_response_id && !seen[2].previous_response_id)
  assert.match(JSON.stringify(seen[1].input), /old crop/)
  assert.doesNotMatch(JSON.stringify(seen[1].input), /new crop/)
  assert.match(JSON.stringify(seen[2].input), /orchard notes.*new crop/)
  assert.doesNotMatch(JSON.stringify(seen[2].input), /old crop/)
  assert.equal(seen[3].previous_response_id, 'orchard-3')
  assert.deepEqual(seen[3].input.map(i => i.type), ['function_call_output'])
  assert.equal(seen.length, 5)
  assert.ok(!seen[4].previous_response_id)
  assert.deepEqual(seen[4].input.slice(0, 2), seen[2].input)
  assert.deepEqual(seen[4].input.slice(2).map(i => [i.type, i.call_id]),
    [['function_call', 'fruit'], ['function_call_output', 'fruit']])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('GPT full access keeps public summaries, progress, tool activity and final text separate', webOptions, async t => {
  const { call, chat, until, seen, restart } = await webFixture(t, (_, step) => {
    if (step !== 1) return 'finished'
    const tool = ['tool_search', { query: 'list_automations' }, 'orchard-id']
    tool.preview = [{ reasoning_summary: 'checking' }, { reasoning_details: [
      { type: 'reasoning.summary', summary: ' fruit' }, { type: 'other', text: 'discard-me' },
    ] }, { content: 'progress' }]
    return tool
  }, { desktop: true, limits: { model: 'gpt-mock' }, orchestrate: false })
  const permission = 'danger-full-access'
  await call(chat + '/configuration', { permission, confirmFullAccess: true })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect', permission })).status, 202)
  const state = await until(s => !s.chat.active || s.pending)
  assert.ok(!state.pending)
  const round = state.rounds[0]
  assert.deepEqual(round.items.map(i => [i.role, i.text]), [
    ['user', 'inspect'], ['reasoning', 'checking fruit'], ['assistant', 'progress'],
    ['tool', 'tool_search'], ['assistant', 'finished'],
  ])
  assert.equal(round.items[3].status, 'completed')
  assert.deepEqual(round.items.filter(i => i.role === 'assistant').map(i => i.phase), ['commentary', 'final_answer'])
  assert.ok(round.ended >= round.started)
  assert.doesNotMatch(JSON.stringify(seen[1].messages), /checking fruit|discard-me/)
  await restart()
  assert.deepEqual((await until(() => true)).rounds[0].items, round.items)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('approval cycles reset when the model advances', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, (_, step) =>
    step <= 34 ? patch('*** Add File: step-' + step + '.txt\n+fruit') : 'done', { desktop: true, limits: { model: 'gpt-mock' } })
  const id = crypto.randomUUID()
  await call(chat + '/turns', { id, text: 'inspect orchard' })
  let state = await until(s => s.pending || !s.chat.active)
  while (state.pending) {
    const challenge = state.pending.id
    assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge, allow: true })).status, 204)
    state = await until(s => !s.chat.active || (s.pending && s.pending.id !== challenge))
  }
  assert.equal(state.rounds[0].status, 'completed')
  assert.equal(seen.length, 35)
  // Only real user input may appear as a user turn between GPT tool calls.
  assert.ok(seen.at(-1).tools.some(t => t.function.name === 'tool_search'))
  for (const { messages } of seen)
    assert.deepEqual(messages.filter(m => m.role === 'user').map(m => m.content), ['inspect orchard'])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('interactive tool loops continue across cold and warm steps beyond the former turn cap', webOptions, async t => {
  const usage = (_, step) => ({ prompt_tokens: 370000, completion_tokens: 1000, total_tokens: 371000,
    ...(step === 1 ? {} : { prompt_tokens_details: { cached_tokens: step === 2 ? 0 : 369000 } }) })
  const { call, chat, workspace, until } = await webFixture(t, (_, step) => step < 3
    ? readFruit : 'apple', { usage, orchestrate: false,
      limits: { window: 1_000_000, output: 128_000 } })
  await writeFile(path.join(workspace, 'fruit.txt'), 'pear')
  const id = crypto.randomUUID()
  await call(chat + '/turns', { id, text: 'inspect' })
  let state = await until(s => s.pending || !s.chat.active)
  while (state.pending) {
    const challenge = state.pending.id
    assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge, allow: true })).status, 204)
    state = await until(s => !s.chat.active || (s.pending && s.pending.id !== challenge))
  }
  assert.equal(state.rounds[0].status, 'completed')
  assert.equal(state.rounds[0].tokens, 1113000)
  const sessions = path.join(workspace, '..', 'maf', 'sessions')
  const journal = (await readdir(sessions, { recursive: true })).find(f => path.basename(f) === 'usage')
  assert.equal(JSON.parse(await readFile(path.join(sessions, journal), 'utf8')).tokens, 744000)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('view_image supplies workspace bytes only to the next inference', {
  ...webOptions, skip: !['win32', 'linux'].includes(process.platform)
}, async t => {
  const png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
  const { call, chat, seen, workspace, until } = await webFixture(t, (_, step) => {
    if (step === 1) return ['view_image', { path: './fruit.png' }]
    if (step === 2) return ['view_image', { path: '../other.png' }]
    if (step === 4) return ['view_image', { path: path.resolve(workspace, '../other.png') }]
    return 'done'
  }, { orchestrate: false })
  for (const name of ['fruit.png', '../other.png']) await writeFile(path.join(workspace, name), Buffer.from(png, 'base64'))
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect' })).status, 202)
  await until(s => s.pending || !s.chat.active)
  const state = await until(() => true)
  assert.equal(state.rounds[0].status, 'completed')
  const image = seen[1].messages.at(-1).content.find(part => part.type === 'image_url')
  assert.equal(image.image_url.url, 'data:image/png;base64,' + png)
  assert.match(seen[2].messages.at(-1).content, /inside the workspace/)
  assert.ok(!JSON.stringify([state, seen[2]]).includes(png))
  const [opened, rejected] = state.rounds[0].items.filter(item => item.text === 'view_image')
  assert.ok(opened.image && state.images[opened.image], JSON.stringify([opened, Object.keys(state.images)]))
  const [preview] = state.images[opened.image]
  assert.equal(preview.mediaType, 'image/png')
  assert.equal(rejected.image, undefined)
  const receipt = await call(`${chat}/images/${preview.message}/${preview.index}`)
  assert.equal((await receipt.json()).data, png)
  const forked = await (await call(`${chat}/fork`, {})).json()
  const forkedReceipt = await call(`chats/${forked.id}/images/${preview.message}/${preview.index}`)
  assert.equal(forkedReceipt.status, 200)
  assert.equal((await forkedReceipt.json()).data, png)

  const permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { permission, confirmFullAccess: true })).ok)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect again', permission })).status, 202)
  await until(s => !s.chat.active)
  assert.equal(seen[4].messages.at(-1).content.find(p => p.type === 'image_url').image_url.url, 'data:image/png;base64,' + png)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('update_plan replaces the plan, rejects two active steps and survives a restart', webOptions, async t => {
  const plan = [{ step: 'pick pears', status: 'in_progress' }, { step: 'pick apples', status: 'pending' }]
  const { call, chat, seen, until, restart } = await webFixture(t, (_, step) => {
    if (step === 1) return ['update_plan', { plan, explanation: 'fruit' }]
    if (step === 2) return ['update_plan', { plan: plan.map(item => ({ ...item, status: 'in_progress' })) }]
    if (step === 4) return ['update_plan', { plan: plan.map(item => ({ ...item, status: 'completed' })) }]
    return 'done'
  }, { orchestrate: false })
  for (const text of ['plan', 'finish']) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const state = await until(s => s.pending || !s.chat.active)
    assert.equal(state.rounds.at(-1).status, 'completed')
    if (text === 'plan') await restart()
  }
  assert.match(seen[1].messages.at(-1).content, /Plan updated/)
  assert.doesNotMatch(seen[2].messages.at(-1).content, /Plan updated/)
  assert.match(JSON.stringify(seen[3].messages), /pick pears/)
  assert.match(seen[4].messages.at(-1).content, /Plan updated/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('discovery exposes only requested functions, dispatches them and resets next turn', webOptions, async t => {
  const { call, chat, seen, until } = await webFixture(t, (_, step) => {
    if (step === 1) return ['tool_search', { query: 'file_memory_ls file_memory_grep' }]
    if (step === 2) return ['tool_search', { query: 'list_automations' }]
    if (step === 3) return ['list_automations', {}]
    return 'done'
  }, { desktop: true, orchestrate: false })
  for (const text of ['inspect', 'again']) {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text })).status, 202)
    const { pending } = await until(s => s.pending || !s.chat.active)
    if (pending) await call(chat + '/turns/' + id + '/approve', { challenge: pending.id, allow: true })
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  }
  const names = seen.map(r => r.tools.map(t => t.function.name))
  assert.ok(['apply_patch', 'exec_command', 'tool_search', 'update_plan',
    ...(['win32', 'linux'].includes(process.platform) ? ['view_image'] : [])].every(name => names[0].includes(name)))
  assert.ok(!names[0].includes('list_automations'))
  if (names[0].includes('load_skill')) assert.ok(['read_skill_resource', 'run_skill_script'].every(name => names[0].includes(name)))
  assert.ok(names.every(list => !list.some(n => n.startsWith('file_memory_'))))
  assert.deepEqual(names[1], names[0])
  assert.deepEqual(names[2].filter(n => !names[0].includes(n)), ['list_automations'])
  assert.equal(seen[3].messages.at(-1).role, 'tool')
  assert.doesNotMatch(JSON.stringify(seen[3].messages.at(-1).content), /not found|failed|error/i)
  assert.deepEqual(names[4], names[0])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('discovered desktop tools respect restricted approval and full access', webOptions, async t => {
  let tool = ['list_automations', {}]
  const { call, until, requests, chat } = await webFixture(t, (_, step) =>
    step % 3 === 1 ? ['tool_search', { query: tool[0] }] :
      step % 3 === 2 ? tool : 'done', { desktop: true, orchestrate: false })
  async function send(permission) {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text: 'desktop automation', permission })).status, 202)
    return id
  }

  const restricted = await send('workspace-write')
  const restrictedState = await until(s => s.pending || !s.chat.active)
  assert.equal(restrictedState.pending?.tool, 'list_automations')
  assert.deepEqual(requests, [])
  assert.equal((await call(chat + '/turns/' + restricted + '/approve', {
    challenge: restrictedState.pending.id, allow: false,
  })).status, 204)
  await until(s => !s.chat.active)

  const permission = 'danger-full-access'
  assert.equal((await call(chat + '/configuration', { permission, confirmFullAccess: true })).status, 200)
  await send(permission)
  const listed = await until(s => s.pending || !s.chat.active)
  assert.ok(!listed.pending)
  assert.equal(listed.rounds.at(-1).status, 'completed')
  assert.deepEqual(requests, [{ action: 'list' }])

  tool = ['run_automation', { taskId: 'fixture', name: 'Fixture' }]
  await send(permission)
  const startState = await until(s => s.pending || !s.chat.active)
  assert.ok(!startState.pending)
  assert.equal(startState.rounds.at(-1).status, 'completed')
  assert.deepEqual(requests, [{ action: 'list' }, { action: 'start', taskId: 'fixture', name: 'Fixture' }])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('scheduled turns wait for foreground approval and never join its queue', webOptions, async t => {
  const { call, until, requests, scheduled, chat } = await webFixture(t, (_, step) => step === 1 ? ['tool_search', { query: 'create_schedule' }] : step === 2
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
  for (const tool of ['create_schedule', 'update_schedule', 'run_automation', 'exec_command', 'write_stdin', 'view_image', 'update_plan', 'apply_patch', 'ListAgentTargets'])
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
test('fork restores attachment content and paired tool results without executing the tool again', webOptions, async t => {
  const { call, chat, until, seen, restart, workspace } = await webFixture(t, (_, step) =>
    step === 1 ? [...readFruit, 'read-fruit'] : 'done')
  await writeFile(path.join(workspace, 'fruit.txt'), 'violet')
  const files = [{ name: 'note', mediaType: 'text/plain', base64: Buffer.from('orchid').toString('base64') }]
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'inspect', files })).status, 202)
  const { pending } = await until(s => s.pending || !s.chat.active)
  if (pending) await call(chat + '/turns/' + id + '/approve', { challenge: pending.id, allow: true })
  await until(s => !s.chat.active)
  const branch = 'chats/' + (await (await call(chat + '/fork', {})).json()).id
  await restart()
  assert.equal((await call(branch + '/turns', { id: crypto.randomUUID(), text: 'continue' })).status, 202)
  await until(s => !s.chat.active, branch)
  const history = seen.at(-1).messages
  assert.match(JSON.stringify(history), /orchid/)
  assert.match(JSON.stringify(history), /violet/)
  assert.equal(history.filter(m => m.tool_calls?.some(c => c.id === 'read-fruit')).length, 1)
  assert.equal(history.filter(m => m.tool_call_id === 'read-fruit').length, 1)
  assert.equal(seen.length, 3)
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

// Anchor: Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle
test('fork carries the current local permission without exporting a full-access grant', webOptions, async t => {
  const fixture = await webFixture(t, () => 'ok')
  const { call, chat, restart, until } = fixture
  await sendTurn(fixture, 'original')
  const fork = async (body, headers) => {
    const response = await call(chat + '/fork', body, 'POST', headers)
    assert.equal(response.status, 200)
    return response.json()
  }
  assert.equal((await fork({})).permission, 'workspace-write')
  const full = 'danger-full-access'
  assert.equal((await call(chat + '/configuration', { permission: full, confirmFullAccess: true })).status, 200)
  const branch = await fork({ turns: 1 })
  assert.equal(branch.permission, full)
  assert.equal((await fork({}, { Forwarded: 'for=192.0.2.1' })).permission, 'read-only')
  assert.equal((await call(chat + '/configuration', { permission: 'read-only' })).status, 200)
  assert.equal((await fork({})).permission, 'read-only')
  await restart()
  assert.equal((await until(() => true, 'chats/' + branch.id)).chat.permission, full)
  assert.equal((await until(() => true)).chat.permission, 'read-only')
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('session mode controls the actual delegation tools independently of permissions', webOptions, async t => {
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
    assert.ok(tools.includes('exec_command') && tools.includes('apply_patch'))
    for (const name of names) assert.equal(tools.includes(name), route === chat, name)
  }
  for (const enabled of [false, true]) {
    const next = await (await change(enabled)).json()
    assert.equal(next.permission, draft.permission)
    assert.equal(next.orchestrate, enabled)
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'more fruit' })).status, 202)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
    for (const name of names) assert.equal(seen.at(-1).tools.some(t => t.function.name === name), enabled, name)
    assert.ok(seen.at(-1).messages.some(message => message.role === 'assistant' && message.content === 'plum'))
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md#web-interjection-and-queueing
test('a local queued prompt uses the next mode and retains the registered executor catalog', webOptions, async t => {
  const paused = Promise.withResolvers()
  const { chat, call, until, seen } = await webFixture(t, (_, step) => step === 1 ? { pause: paused.promise } : 'done',
    { orchestrate: false, peer: routePeer })
  t.signal.addEventListener('abort', () => paused.resolve(), { once: true })
  const first = crypto.randomUUID(), second = crypto.randomUUID()
  const permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { permission, confirmFullAccess: true })).ok)
  assert.equal((await call(chat + '/turns', { id: first, text: 'standalone', permission })).status, 202)
  await until(s => s.chat.active === first)
  try {
    assert.ok((await call(chat + '/configuration', { orchestrate: true })).ok)
    assert.equal((await call(chat + '/turns', { id: second, text: 'queued delegation', mode: 'queue', permission })).status, 202)
  } finally { paused.resolve() }
  await until(s => !s.chat.active && s.rounds.some(round => round.id === second))
  const { rounds } = await until(s => !s.chat.active)
  assert.deepEqual(rounds.map(round => [round.status, round.selection.orchestrate]), [['completed', false], ['completed', true]])
  assert.ok(!seen[0].tools.some(tool => tool.function.name === 'Fanout'))
  const queued = seen.find(request => request.messages.at(-1).content === 'queued delegation')
  assert.ok(queued, JSON.stringify(seen.map(request => request.messages.at(-1))))
  assert.ok(queued.tools.some(tool => tool.function.name === 'ListAgentTargets'))
  assert.ok(queued.messages.some(message => message.role === 'user' && message.content === 'standalone'))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('confirmed default full access applies only to new local interactive sessions', webOptions, async t => {
  const { call, restart, until } = await webFixture(t, () => 'ok')
  const preexisting = (await until(() => true)).chat
  const { revision } = await (await call('preferences')).json()
  const value = { defaultPreset: 'danger-full-access' }
  const change = { namespace: 'permission', value, revision }
  assert.equal((await call('preferences', change)).status, 403)
  assert.equal((await call('preferences', { ...change, confirmFullAccess: true })).status, 200)
  await restart()
  const create = async extra => {
    const response = await call('chats', { model: preexisting.model, workspace: 'default', ...extra })
    assert.equal(response.status, 200)
    return (await response.json()).permission
  }
  assert.equal(await create({ useDefaultPermission: true }), value.defaultPreset)
  assert.equal(await create({ useDefaultPermission: true, preview: true }), 'read-only')
  assert.equal(await create({}), 'read-only')
  assert.equal((await until(() => true)).chat.permission, preexisting.permission)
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
    if (event === 'PreToolUse' && tool === 'read')
      console.log(JSON.stringify({hookSpecificOutput:{hookEventName:event,permissionDecision:'deny'}}))
  `)
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages, tools }, step) => {
    if (step === 1) return ['Spawn', { agent: 'researcher', task: 'inspect fruit.txt' }]
    if (messages.at(-1).role === 'user' && !tools.some(t => t.function.name === 'Spawn')) return ['read', { fileName: 'fruit.txt' }]
    return 'finished'
  }, { env: { HERON_MAF_HOOKS: config } })
  await writeFile(path.join(workspace, 'fruit.txt'), 'hidden-nectarine')
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'inspect', permission: 'workspace-write' })).status, 202)
  const s = await until(v => !v.chat.active || v.pending)
  assert.equal(s.rounds.at(-1).status, 'completed')
  const log = (await readFile(path.join(dir, 'events'), 'utf8')).trim().split('\n').map(line => JSON.parse(line))
  assert.deepEqual(log.filter(([, tool]) => tool === 'read'), [['PreToolUse', 'read', 'researcher']])
  assert.deepEqual(log.filter(([, tool]) => tool === 'Spawn').map(([event]) => event), ['PreToolUse', 'PostToolUse'])
  assert.deepEqual(log.filter(([, tool]) => !tool).map(([event]) => event),
    ['SessionStart', 'UserPromptSubmit', 'SubagentStart', 'SubagentStop', 'Stop'])
  assert.ok(JSON.stringify(seen).includes('denied by PreToolUse'))
  assert.doesNotMatch(JSON.stringify(seen), /hidden-nectarine/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a disconnected checkpoint stream cannot replace committed history, even after restart', webOptions, async t => {
  const fixture = await webFixture(t, (_, step) => step === 3
    ? { preview: [{ content: 'partial harvest' }], disconnect: true } : 'ready', { orchestrate: false })
  const { call, chat, until, restart, seen } = fixture
  assert.equal((await sendTurn(fixture, 'first planting')).status, 'completed')
  assert.equal((await sendTurn(fixture, 'last planting')).status, 'completed')
  const failed = await call(chat + '/compact', {})
  assert.equal(failed.status, 409)
  assert.doesNotMatch(await failed.text(), /partial harvest/)
  await restart()
  const state = await until(() => true)
  assert.ok(!state.rounds.some(r => r.items.some(i => i.role === 'compaction')))
  assert.equal((await sendTurn(fixture, 'inspect')).status, 'completed')
  const history = JSON.stringify(seen.at(-1).messages)
  assert.match(history, /first planting.*last planting.*inspect/)
  assert.doesNotMatch(history, /partial harvest/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('switching model during compression keeps the old request and resumes the checkpoint on the new model', webOptions, async t => {
  const started = Promise.withResolvers()
  const resume = Promise.withResolvers()
  const { call, chat, until, endpoint, seen, restart } = await webFixture(t, async request => {
    if (!request.messages.at(-1).content.includes('structured checkpoint')) return 'orchard reply'
    started.resolve(request.model)
    await resume.promise
    return 'orchard checkpoint'
  }, { limits: { model: 'gpt-mock' }, orchestrate: false })
  const { id: model } = await (await call('models', {
    provider: 'fixture', model: 'claude-mock', api: 'openai-completions', endpoint,
  })).json()
  async function send(text) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  }
  await send('old fruit')
  await send('recent fruit')
  const compact = call(chat + '/compact', {})
  let commandId
  try {
    assert.equal(await Promise.race([started.promise, compact.then(r => r.status)]), 'gpt-mock')
    const live = await until(s => Boolean(s.manualCompaction))
    commandId = live.manualCompaction.commandId
    assert.ok(commandId)
    assert.equal(live.chat.active, null)
    assert.equal((await call(chat + '/configuration', { model })).status, 200)
  } finally { resume.resolve() }
  const response = await compact
  assert.equal(response.status, 200)
  const compacted = await response.json()
  assert.equal(compacted.model, model)
  assert.ok(compacted.contextTokens > 0)
  const settled = await until(s => s.rounds.at(-1)?.items.some(i => i.sourceCommandId === commandId))
  assert.equal(settled.manualCompaction ?? null, null)
  await restart()
  const markers = (await until(s => !s.chat.active)).rounds.at(-1).items.filter(i => i.role === 'compaction')
  assert.deepEqual(markers.map(i => i.text), ['orchard checkpoint'])
  assert.equal(markers[0].sourceCommandId, commandId)
  await send('continue')
  assert.equal(seen.at(-1).model, 'claude-mock')
  const messages = JSON.stringify(seen.at(-1).messages)
  assert.match(messages, /orchard checkpoint.*recent fruit.*continue/)
  assert.doesNotMatch(messages, /old fruit/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('model switch after restart preserves text and removes old tool protocol only once', webOptions, async t => {
  const { call, chat, until, endpoint, seen, restart } = await webFixture(t, (_, step) =>
    step === 1 || step === 3 ? ['tool_search', { query: 'list_automations' }, 'fruit-' + step] : 'orchard answer',
    { desktop: true, limits: { model: 'gpt-mock' }, orchestrate: false })
  const { id: model } = await (await call('models', {
    provider: 'fixture', model: 'claude-mock', api: 'openai-completions', endpoint,
  })).json()
  async function send(text) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const state = await until(s => !s.chat.active)
    assert.equal(state.rounds.at(-1).status, 'completed')
  }
  await send('pick fruit')
  assert.match(JSON.stringify(seen[1].messages), /fruit-1/)
  assert.equal((await call(chat + '/configuration', { model })).status, 200)
  await restart()
  await send('continue')
  const switched = JSON.stringify(seen[2].messages)
  assert.match(switched, /pick fruit.*orchard answer.*continue/)
  assert.doesNotMatch(switched, /fruit-1|tool_call_id|tool_calls/)
  await restart()
  await send('more')
  assert.match(JSON.stringify(seen[4].messages), /fruit-3/)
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

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a broken model stream preserves a queued batch and its unacknowledged steer across restart', webOptions, async t => {
  const started = Promise.withResolvers(), advance = Promise.withResolvers()
  const entered = Promise.withResolvers(), release = Promise.withResolvers()
  const close = Promise.withResolvers()
  const { call, chat, until, restart, seen } = await webFixture(t, async (_, step) => {
    if (step === 1) { started.resolve(); await advance.promise }
    if (step === 2) { entered.resolve(); await release.promise; return 'checking' }
    if (step === 3) return {
      preview: [{ content: 'un' }, { content: 'finish' }, { content: 'ed' }],
      pause: close.promise, disconnect: true,
    }
    return 'ok'
  }, { desktop: true, orchestrate: false, limits: { model: 'gpt-mock' } })
  const send = async text => {
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text, mode: 'queue' })).status, 202)
    return id
  }
  const done = id => until(s => s.rounds.some(r => r.id === id && r.status !== 'running'))
  await send('apple')
  let id
  try {
    await started.promise
    id = await send('pick pears')
    await send('bring a basket')
  } finally { advance.resolve() }
  const steer = { requestId: crypto.randomUUID(), target: 'main', text: 'leave the green ones' }
  try {
    await entered.promise
    for (let i = 0; i < 2; i++)
      assert.equal((await call(chat + '/turns/' + id + '/steer', steer)).status, 204)
  } finally { release.resolve() }
  // The tail must be visible even if no further frame or completion ever arrives.
  try {
    await until(s => s.rounds.at(-1)?.items.some(i => i.text === 'unfinished' && i.status === 'streaming'))
  } finally { close.resolve() }
  const failed = (await done(id)).rounds.at(-1)
  assert.equal(failed.status, 'failed')
  assert.equal(failed.items.find(i => i.text === 'unfinished').status, 'interrupted')
  assert.equal(failed.items.at(-1).errorCode, 'STREAM_CLOSED')
  const trace = failed.items.at(-1).errorTrace
  assert.match(trace, /System\.InvalidOperationException.*\r?\n  .+ IL_/)
  assert.doesNotMatch(trace, /The model stream ended|pick pears|\.cs:line/)
  assert.deepEqual(failed.items.filter(i => i.role === 'user').map(i => i.status), ['delivered', 'delivered', null])
  await restart()
  const restored = await until(() => true)
  assert.equal(restored.chat.active, null)
  assert.equal(restored.rounds.find(r => r.id === id).items.at(-1).errorTrace, trace)
  assert.equal(seen.length, 3)
  await done(await send('continue'))
  await done(await send('done'))
  assert.deepEqual(seen.at(-1).messages.filter(m => m.role === 'user').map(m => m.content),
    ['apple', 'pick pears', 'bring a basket', steer.text, 'continue', 'done'])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('Web inbox admits a steer at the next step and drains edited follow-ups once after that turn', webOptions, async t => {
  const entered = Promise.withResolvers()
  const finish = Promise.withResolvers()
  const { call, chat, until, seen, endpoint } = await webFixture(t, async (_, step) => {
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
    const { id: model } = await (await call('models', {
      provider: 'fixture', model: 'pear', api: 'openai-completions', endpoint,
    })).json()
    const updateTurn = await call(chat + '/configuration', { model, orchestrate: false })
    assert.equal(updateTurn.status, 200)
    const changed = await updateTurn.json()
    assert.equal(changed.runningSelection.orchestrate, true)
    assert.equal(changed.orchestrate, false)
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
  assert.deepEqual(seen.map(request => request.model), ['sample', 'sample', 'pear'])
  assert.deepEqual(seen.map(request => request.tools.some(t => t.function.name === 'Fanout')), [true, true, false])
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
    step === 1 ? patch('*** Add File: mock.txt\n+fruit') : 'ok')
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
    step === 1 ? patch('*** Add File: mock.txt\n+pear')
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
    if (messages.at(-1).role === 'user') return ['read', { fileName: 'fruit.txt' }]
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
  const reads = first.filter(i => i.text === 'read')
  assert.equal(reads.length, 2)
  for (const read of reads) {
    assert.ok(first.some(i => i.id === read.parent && ['researcher', 'reviewer'].includes(i.text)))
    assert.equal(read.detail, 'fruit.txt')
    assert.equal(JSON.parse(read.toolInput).fileName, 'fruit.txt')
    assert.match(read.toolOutput, /nectarine-marker/)
    assert.equal(read.status, 'completed')
  }
  const workers = seen.filter(s => /You are (researcher|reviewer)\./.test(JSON.stringify(s.messages[0])))
  assert.equal(workers.filter(s => JSON.stringify(s.messages.at(-1)).includes('nectarine-marker')).length, 4)
  for (const { tools } of workers) {
    const names = tools.map(t => t.function.name)
    assert.ok(names.includes('read'))
    assert.ok(!names.some(n => /^(exec_command|write_stdin|apply_patch|run_shell|file_access_(write|edit|delete))$/.test(n)))
  }
})

async function fruitMCP(t, invoked = []) {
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
  return 'http://127.0.0.1:' + service.address().port + '/mcp'
}

// Anchor: Docs/architecture/ARCHITECTURE.md
test('MCP preferences persist, retain the management inventory and filter discovery', webOptions, async t => {
  const { call, chat, seen, until, restart } = await webFixture(t, (_, step) =>
    step % 2 === 1 ? ['tool_search', { query: 'fruit' }] : 'done',
    { mcp: await fruitMCP(t), orchestrate: false })
  const name = 'fruit'
  const save = rule => call('capabilities/mcp/tools', { name, rule })
  const probe = async () => (await call('capabilities/mcp', { name })).json()
  assert.equal((await save({ allowNew: false, exceptions: ['apple', 'apple'] })).status, 400)
  const rule = { allowNew: false, exceptions: ['apple'] }
  assert.equal((await save(rule)).status, 204)
  await restart()
  assert.deepEqual(await probe(), { rule, tools: ['mcp__fruit__apple', 'mcp__fruit__pear'] })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  await until(s => !s.chat.active)
  assert.deepEqual(seen[1].tools.map(t => t.function.name).filter(n => n.startsWith('mcp__')), ['mcp__fruit__apple'])
  assert.equal((await save({ allowNew: true, exceptions: ['apple'] })).status, 204)
  assert.deepEqual((await probe()).rule.exceptions, ['apple'])
  const id = crypto.randomUUID()
  assert.equal((await call(chat + '/turns', { id, text: 'collect again' })).status, 202)
  await until(s => !s.chat.active && s.rounds.at(-1)?.id === id)
  assert.deepEqual(seen[3].tools.map(t => t.function.name).filter(n => n.startsWith('mcp__')), ['mcp__fruit__pear'])
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a fixed agent tool list can name one MCP function without granting discovery or sibling tools', webOptions, async t => {
  const { call, chat, seen, until } = await webFixture(t, (_, step) => step === 1
    ? ['Spawn', { agent: 'picker', task: 'collect' }] : 'done',
  { mcp: await fruitMCP(t), roles: [{ name: 'picker', instructions: 'Harvest apples', allowedTools: ['mcp__fruit__apple'] }] })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  assert.equal((await until(s => !s.chat.active)).rounds.at(-1).status, 'completed')
  const child = seen.find(req => JSON.stringify(req.messages[0]).includes('Harvest apples') && !req.tools?.some(t => t.function.name === 'Spawn'))
  assert.deepEqual((child.tools ?? []).map(t => t.function.name), ['mcp__fruit__apple'])
  assert.ok(!seen[0].tools.some(t => t.function.name.startsWith('mcp__')))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('parallel workers isolate MCP discovery, queue duplicate call IDs and preserve sibling results on denial', webOptions, async t => {
  const invoked = []
  const mcp = await fruitMCP(t, invoked)
  const steps = new Map()
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages }) => {
    const role = JSON.stringify(messages[0]).match(/You are (\w+)\./)?.[1]
    const step = steps.get(role) ?? 0
    steps.set(role, step + 1)
    if (role === 'manager') return step ? 'summary' : ['Fanout', { agents: ['researcher', 'reviewer'], task: 'inspect' }]
    const item = role === 'researcher' ? 'apple' : 'pear'
    if (!step) return ['tool_search', { query: item }, 'find']
    if (step === 1 || (role === 'reviewer' && step === 2)) return ['mcp__fruit__' + item, {}, 'same-' + step]
    return 'orchard-success'
  }, { mcp })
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
test('oversized file output retains a marked prefix and the child can finish', webOptions, async t => {
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['Fanout', { agents: ['researcher'], task: 'inspect fruit.txt' }]
    if (messages.at(-1).role === 'user') return ['read', { fileName: 'fruit.txt' }]
    return 'finished'
  })
  await writeFile(path.join(workspace, 'fruit.txt'), 'nectarine-' + 'a'.repeat(100000) + '-apricot')
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  const result = JSON.stringify(seen[2].messages.at(-1))
  assert.match(result, /nectarine-.*Partial file result/)
  assert.doesNotMatch(result, /-apricot/)
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('same-role workers share the declared Pregel lock but charge independent budgets', webOptions, async t => {
  let active = 0, peak = 0
  const { call, chat, workspace, until } = await webFixture(t, async ({ messages }, step) => {
    if (step === 1) return ['Fanout', { agents: Array(4).fill('reviewer'), task: 'inspect' }]
    if (messages.at(-1).role === 'tool') return 'summary'
    peak = Math.max(peak, ++active)
    await new Promise(resolve => setTimeout(resolve, 100))
    active--
    return 'pear'
  }, {
    roles: [{ name: 'reviewer', mutexRules: [{ key: 'orchard', maxConcurrency: 1 }] }],
    usage: { prompt_tokens: 70000, completion_tokens: 1000, total_tokens: 71000, prompt_tokens_details: { cached_tokens: 65000 } }
  })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).items.filter(i => i.text === 'reviewer' && i.status === 'completed').length, 4)
  assert.equal(peak, 1)
  const sessions = path.join(workspace, '..', 'maf', 'sessions')
  const journal = (await readdir(sessions, { recursive: true })).find(f => path.basename(f) === 'usage')
  const charges = JSON.parse(await readFile(path.join(sessions, journal), 'utf8'))
  assert.deepEqual(Object.values(charges.children), Array(4).fill(6000))
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('group chat charges successive rounds by seat even for identical roles', webOptions, async t => {
  const { call, chat, until, seen } = await webFixture(t, ({ messages }, step) => {
    if (step === 1) return ['GroupChat', { agents: ['researcher', 'researcher'], topic: 'inspect', rounds: 3 }]
    if (messages.at(-1).role === 'tool') return 'summary'
    return 'apple'
  }, { env: { HERON_MAF_CHILD_MAX_TOKENS: '2000' },
    usage: { prompt_tokens: 700, completion_tokens: 300, total_tokens: 1000 } })
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect' })).status, 202)
  const state = await until(s => !s.chat.active)
  assert.equal(state.rounds.at(-1).status, 'completed')
  assert.match(JSON.stringify(seen.at(-1).messages.at(-1)), /child_budget/)
  assert.equal(seen.length, 6) // manager twice, each seat twice before its quota runs out
  const seats = state.chat.subagentCatalog
  assert.equal(seats.length, 2)
  assert.notEqual(seats[0].id, seats[1].id)
  for (const [index, seat] of seats.entries()) {
    const thread = childTranscript(state, seat.id, new Map())
    assert.equal(thread.chat.parentSessionId, state.chat.id)
    assert.equal(thread.rounds.length, 3)
    assert.deepEqual(thread.rounds.map(r => r.items[0].text),
      [1, 2, 3].map(n => `Group Chat · #${index + 1} · ${n}/3\n\ninspect`))
  }
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('fanout approvals are owned by the live parent, independent of duplicate model call IDs and revoked by cancellation', webOptions, async t => {
  const { call, chat, workspace, until, seen } = await webFixture(t, ({ messages, tools }, step) => {
    if (step === 1) return ['Handoff', { agent: 'implementer', task: 'prepare' }]
    if (step === 2 || messages.at(-1).role !== 'user') return 'finished'
    if (tools.some(t => t.function.name === 'Fanout'))
      return ['Fanout', { agents: ['manager', 'implementer'], task: 'collect' }]
    return [...patch('*** Add File: sample-' + step + '.txt\n+plum'), 'same']
  })
  const permission = 'workspace-write'
  await call(chat + '/configuration', { permission })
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
    assert.ok(names.includes('apply_patch'))
    assert.match(worker.tools.find(t => t.function.name === 'exec_command').function.description, /sandboxed/)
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
  const file = request => path.join(workspace, JSON.parse(request.arguments).input.match(/Add File: (.+)/)[1])
  assert.ok(!existsSync(file(first)))
  assert.ok(existsSync(file(second)))
  const cancelled = await delegate()
  assert.equal((await call(cancelled.route + '/cancel', {})).status, 204)
  const stopped = await until(s => !s.chat.active)
  assert.equal(stopped.rounds.at(-1).status, 'cancelled')
  assert.equal((await call(cancelled.route + '/approve', { challenge: cancelled.first.id, allow: true })).status, 409)
  assert.ok(!existsSync(file(cancelled.first)))

  const full = 'danger-full-access'
  await call(chat + '/configuration', { permission: full, confirmFullAccess: true })
  const before = (await readdir(workspace)).filter(name => name.startsWith('sample-')).length
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'collect tasks', permission: full })).status, 202)
  const granted = await until(s => s.pending || !s.chat.active)
  assert.ok(!granted.pending)
  assert.equal(granted.rounds.at(-1).status, 'completed')
  assert.equal((await readdir(workspace)).filter(name => name.startsWith('sample-')).length, before + 2)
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
