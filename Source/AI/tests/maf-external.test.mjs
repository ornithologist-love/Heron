// Anchor: Docs/architecture/ARCHITECTURE.md
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { createServer } from 'node:http'
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'
import { runtimeBinary } from './maf-runtime.mjs'

const dll = runtimeBinary()

// A distinct stdio peer per prompt. No actual Codex installation or account is consulted.
async function peer() {
  const { default: check } = await import('node:assert/strict')
  const { createInterface } = await import('node:readline')
  const send = message => console.log(JSON.stringify(message))
  const threadId = 'orchard', child = { threadId: 'branch', turnId: 'leaf' }
  let resume, turnId, steer, foreign, conflict
  for await (const line of createInterface({ input: process.stdin })) {
    const { method, params, id, result, error } = JSON.parse(line)
    const reply = result => send({ id, result })
    const event = (method, data) => send({ method, params: { threadId, turnId, ...data } })
    if (method === 'initialize') {
      check.equal(process.env.HERON_MAF_TEST_SECRET, undefined)
      reply({})
    } else if (method === 'skills/list') {
      check.deepEqual(params.cwds, [process.cwd()])
      reply({ data: [{ skills: [
        { name: 'pick', description: 'Pick fruit', enabled: true, path: 'mock-skill' },
        { name: 'hidden', enabled: false, path: 'disabled' },
      ] }] })
    } else if (method === 'thread/start' || method === 'thread/resume') {
      resume = method === 'thread/resume'
      if (resume) check.equal(params.threadId, threadId)
      check.equal(params.approvalsReviewer, 'user')
      check.equal(params.sandbox, 'workspace-write')
      reply({ thread: { id: threadId } })
    } else if (method === 'turn/start') {
      turnId = resume ? 'second' : 'first'
      check.equal(params.input[0].text, resume ? turnId : '$pick first')
      if (!resume) check.deepEqual(params.input[1], { type: 'skill', name: 'pick', path: 'mock-skill' })
      check.equal(params.effort, 'low')
      check.equal(params.model, 'fixture')
      check.equal(params.sandboxPolicy.type, 'workspaceWrite')
      check.equal(params.approvalPolicy, 'on-request')
      reply({ turn: { id: turnId } })
      event('item/agentMessage/delta', { turnId: 'old', itemId: 'x', delta: 'stale' })
      const compact = { type: 'contextCompaction', id: 'compact' }
      event('item/started', { turnId: 'old', item: { ...compact, id: 'stale' } })
      event('item/started', { item: compact })
      if (!resume) event('item/completed', { item: compact })
      event('item/started', { item: { id: 'pick', type: 'commandExecution', command: 'echo fruit' } })
      event('item/commandExecution/outputDelta', { itemId: 'pick', delta: '\x1b[32mfruit\x1b[0m\napi_key=' })
      event('item/commandExecution/outputDelta', { itemId: 'pick', delta: 'fixture-only\n' })
      event('item/completed', { item: { id: 'pick', type: 'commandExecution', exitCode: 0 } })
      event('item/started', { item: { id: 'crash', type: 'commandExecution', command: 'exit-ntstatus' } })
      event('item/completed', { item: { id: 'crash', type: 'commandExecution', exitCode: 3221225786 } })
      event('item/completed', { item: { id: 'edit', type: 'fileChange', status: 'completed', changes: [{
        path: 'tree/fruit.txt', kind: { type: 'update' }, diff: '@@ -4,1 +4,2 @@\n-old-fruit\n+pear\n+plum\n',
      }] } })
      event('item/started', { item: { id: 'lookup', type: 'webSearch', query: 'pear' } })
      event('item/completed', { item: { id: 'lookup', type: 'webSearch' } })
      event('item/completed', { item: { id: 'page', type: 'webSearch',
        action: { type: 'openPage', url: 'https://example.org/fruit?key=fixture-only' } } })
      const message = (id, text, phase) => ({ item: { id, type: 'agentMessage', text, phase } })
      event('item/started', message('p', '', 'commentary'))
      event('item/agentMessage/delta', { itemId: 'p', delta: 'fruit trees' })
      event('item/completed', message('p', 'fruit'))
      event('item/completed', message('q', 'two', 'partial_answer'))
      event('item/agentMessage/delta', { itemId: 'm', delta: 'fr' })
      event('item/completed', message('m', 'fruit', 'final_answer'))
      event('item/completed', message('m', 'fruit', 'final_answer'))
      event('item/agentMessage/delta', { itemId: 'm', delta: 'late' })
      event('thread/started', { thread: { id: child.threadId, parentThreadId: threadId, agentRole: 'picker' } })
      event('turn/started', { threadId: child.threadId, turn: { id: child.turnId } })
      const ask = (id, owner) => send({ id, method: 'item/commandExecution/requestApproval',
        params: { ...owner, itemId: 'tool', command: 'mock picker' } })
      ask('wrong', { ...child, turnId: 'expired' })
      ask('review', child)
    } else if (id === 'wrong') {
      foreign = !!error
    } else if (method === 'turn/steer') {
      check.equal(params.threadId, threadId)
      check.equal(params.expectedTurnId, turnId)
      if (params.input[0].text === 'mismatch') {
        check.ok(!conflict)
        conflict = true
        reply({ turnId: 'stale' })
        continue
      }
      check.equal(params.input[0].text, 'sort')
      steer = true
      reply({ turnId })
    } else if (id === 'review') {
      check.ok(foreign && steer && !resume)
      check.deepEqual(result, { decision: 'accept' })
      event('turn/completed', { turn: { id: turnId, status: 'completed' } })
    } else if (method === 'turn/interrupt') {
      check.deepEqual(params, { threadId, turnId: 'second' })
      const { writeFileSync } = await import('node:fs')
      writeFileSync('interrupted', turnId)
    }
  }
}

async function launch(t, protocol, fixture, providerGroup, shellToken) {
  const root = await mkdtemp(path.join(tmpdir(), 'agent-external-'))
  const workspace = path.join(root, 'workspace'), config = path.join(root, 'settings.json')
  await mkdir(workspace)
  const transport = typeof fixture === 'function' ? { effort: 'low', command: process.execPath,
    args: ['--input-type=module', '-e', 'await (' + fixture.toString() + ')()'] } : fixture
  const externalAgents = [{ id: protocol, protocol, providerGroup, model: 'fixture', ...transport }]
  await writeFile(config, JSON.stringify({ externalAgents, discoverLocalAgents: false }))
  const system = Object.fromEntries(Object.entries(process.env).filter(([key]) => /^(path|windir|systemroot|dotnet_root|temp|tmp)$/i.test(key)))
  const host = spawn('dotnet', [dll, '--web', '--config', config, '--state-dir', root, '--workspace', workspace,
    ...(shellToken ? ['--token', shellToken] : [])],
    { windowsHide: true, signal: t.signal, env: { ...system, HOME: root, USERPROFILE: root, LOCALAPPDATA: root, HERON_MAF_TEST_SECRET: 'mock' } })
  const exited = once(host, 'exit')
  t.after(async () => {
    host.stdin.end()
    await exited
    await rm(root, { recursive: true, force: true })
  })
  const [line] = await once(createInterface({ input: host.stdout }), 'line')
  const url = new URL(JSON.parse(line).url)
  const headers = { authorization: 'Bearer ' + url.searchParams.get('auth'), 'content-type': 'application/json' }
  const call = (route, body, extraHeaders) => fetch(url.origin + '/api/' + route, {
    headers: { ...headers, ...extraHeaders }, method: body ? 'POST' : 'GET', body: JSON.stringify(body), signal: t.signal
  })
  const { models } = await (await call('bootstrap')).json()
  const model = models.find(m => m.api === protocol && m.model === protocol)
  assert.ok(model)
  const { id } = await (await call('chats', { model: model.id, workspace: 'default', readOnly: false })).json()
  const chat = 'chats/' + id
  async function until(predicate, allowFailure = false, target = chat) {
    const stream = await call(target + '/events')
    let buffer = ''
    for await (const chunk of stream.body.pipeThrough(new TextDecoderStream())) {
      const frames = (buffer + chunk).split('\n\n')
      buffer = frames.pop()
      for (const frame of frames) {
        const state = JSON.parse(frame.slice(6))
        if (!allowFailure) assert.notEqual(state.rounds.at(-1)?.status, 'failed')
        if (predicate(state)) return state
      }
    }
    assert.fail('event stream closed early')
  }
  return { chat, call, until, workspace, root, origin: url.origin, model: model.id }
}

async function questionPeer() {
  const { createInterface } = await import('node:readline')
  const { default: check } = await import('node:assert/strict')
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  const threadId = 'orchard', turnId = 'harvest', sessionId = 'basket'
  let promptID
  const event = (method, item) => send({ method, params: { threadId, turnId, item } })
  function finish(text) {
    if (text) event('item/completed', { type: 'agentMessage', id: 'done', text })
    send({ method: 'turn/completed', params: { threadId, turn: { id: turnId, status: 'completed' } } })
  }
  function ask(id) {
    const item = { id, type: 'agentMessage', delivery: 'async', phase: 'commentary', text: 'Fruit?\n- Pear\n- Plum',
      questions: [{ title: 'Fruit?', options: ['Pear', 'Plum'] }] }
    event('item/started', item)
    event('item/completed', item)
    event('item/completed', item)
  }
  for await (const line of createInterface({ input: process.stdin })) {
    const { method, params, id, result } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') {
      if (params.protocolVersion) check.ok(params.clientCapabilities.elicitation.form)
      reply({ protocolVersion: 1 })
    } else if (method === 'thread/start' || method === 'thread/resume') {
      check.equal(params.config['features.default_mode_request_user_input'], true)
      reply({ thread: { id: threadId } })
    } else if (method === 'turn/start' || method === 'turn/steer') {
      const text = params.input[0].text
      reply(method === 'turn/start' ? { turn: { id: turnId } } : { turnId })
      if (text === 'cancel') {
        for (const id of ['secret', 'withdrawn', 'skip']) {
          send({ id, method: 'item/tool/requestUserInput', params: { threadId, turnId, itemId: id,
            questions: [{ id, question: id, isSecret: id === 'secret' }] } })
          if (id === 'withdrawn') send({ method: 'serverRequest/resolved', params: { threadId, requestId: id } })
        }
      } else if (text === 'begin') {
        send({ id: 'season', method: 'item/tool/requestUserInput', params: { threadId, turnId, itemId: 'time',
          questions: [{ id: 'when', header: 'Season', question: 'When?', options: null }] } })
      } else {
        const [answer] = JSON.parse(text.split('\n')[1])
        const live = method === 'turn/steer'
        check.deepEqual(JSON.parse(answer.questionItemId), ['request_user_input_async', live ? 'first' : 'second', 0])
        check.equal(answer.answer, live ? 'Pear' : 'Plum')
        if (live) ask('second')
        finish(live ? null : 'complete')
      }
    } else if (id === 'secret' || id === 'skip') {
      check.deepEqual(result, { answers: {} })
      if (id === 'skip') finish('cancelled')
    } else if (id === 'season') {
      check.deepEqual(result, { answers: { when: { answers: ['Spring'] } } })
      ask('first')
    } else if (method === 'session/new') {
      reply({ sessionId, models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
    } else if (method === 'session/prompt') {
      const opts = [{ id: 'a', label: 'Pear' }, { id: 'b', label: 'Plum' }]
      send({ id: 'basket', method: 'cursor/ask_question', params: { toolCallId: 'pick',
        questions: [{ id: 'fruit', prompt: 'Pick', allowMultiple: true, options: opts }] } })
      send({ id: 'legacy', method: 'session/request_permission', params: { sessionId,
        toolCall: { toolCallId: 'interaction_pick', title: 'Pick', kind: 'other' },
        options: opts.map(o => ({ optionId: o.id, name: o.label, kind: 'allow_once' })) } })
      send({ id: 'form', method: 'elicitation/create', params: { sessionId, mode: 'form', message: 'Pick',
        requestedSchema: { type: 'object', required: ['fruit'], properties: { fruit: { type: 'array',
          items: { anyOf: opts.map(o => ({ const: o.id, title: o.label })) } } } } } })
      promptID = id
    } else if (id === 'basket') {
      check.deepEqual(result.outcome, { outcome: 'answered', answers: [{ questionId: 'fruit', selectedOptionIds: ['b', 'a'] }] })
    } else if (id === 'legacy') {
      check.deepEqual(result.outcome, { outcome: 'selected', optionId: 'b' })
    } else if (id === 'form') {
      check.deepEqual(result, { action: 'accept', content: { fruit: ['b', 'a'] } })
      send({ method: 'session/update', params: { sessionId, update: { sessionUpdate: 'agent_message_chunk',
        content: { type: 'text', text: 'complete' } } } })
      send({ id: promptID, result: { stopReason: 'end_turn' } })
    }
  }
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md#external-agent-questions
test('Codex questions use the request id, then steer or resume the original thread for asynchronous choices', { timeout: 25000 }, async t => {
  const { chat, call, until } = await launch(t, 'codex', questionPeer)
  const id = crypto.randomUUID(), route = chat + '/turns/' + id + '/answer'
  assert.equal((await call(chat + '/turns', { id, text: 'begin' })).status, 202)
  const first = (await until(s => s.question)).question
  const answers = [{ id: 'when', selected: [], custom: 'Spring' }]
  assert.equal((await call(route, { challenge: 'stale', answers })).status, 409)
  assert.equal((await call(route, { challenge: first.id, answers })).status, 204)
  for (const [choice, live] of [['Pear', true], ['Plum', false]]) {
    const { question } = await until(s => s.question?.questions[0].question === 'Fruit?' && !!s.chat.active === live)
    assert.equal(question.turn, id)
    assert.deepEqual(question.questions[0].options, [{ label: 'Pear' }, { label: 'Plum' }])
    assert.equal((await call(route, { challenge: question.id, answers: [{ id: '0', selected: [choice] }] })).status, 204)
  }
  const final = await until(s => !s.chat.active && s.rounds.at(-1)?.items.at(-1)?.text === 'complete')
  assert.equal(final.question, null)
  assert.equal(final.rounds.at(-1).items[0].text, 'Plum')
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#external-agent-questions
test('Codex questions skip protected input and expire on withdrawal or cancellation', { timeout: 15000 }, async t => {
  const { chat, call, until } = await launch(t, 'codex', questionPeer)
  const id = crypto.randomUUID()
  await call(chat + '/turns', { id, text: 'cancel' })
  const { question } = await until(s => s.question?.questions[0].id === 'skip')
  const cancel = () => call(chat + '/turns/' + id + '/answer', { challenge: question.id, answers: null })
  assert.equal((await cancel()).status, 204)
  const final = await until(s => !s.chat.active)
  assert.equal(final.question, null)
  assert.equal(final.rounds.at(-1).items.at(-1).text, 'cancelled')
  assert.equal((await cancel()).status, 409)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#external-agent-questions
test('ACP questions preserve option IDs, wait under full access and reject invalid or duplicate answers', { timeout: 20000 }, async t => {
  const { chat, call, until } = await launch(t, 'acp', questionPeer, 'cursor')
  const id = crypto.randomUUID(), route = chat + '/turns/' + id + '/answer', permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { permission, confirmFullAccess: true })).ok)
  assert.equal((await call(chat + '/turns', { id, text: 'begin', permission })).status, 202)
  let previous
  for (const key of ['fruit', 'interaction_pick', 'fruit']) {
    const { question, pending } = await until(s => s.question && s.question.id !== previous)
    assert.equal(pending, null)
    assert.equal(question.questions[0].allowCustom, false)
    assert.equal(question.questions[0].id, key)
    const answer = selected => call(route, { challenge: question.id, answers: [{ id: key, selected }] })
    assert.equal((await answer(['Unknown'])).status, 400)
    const selected = key === 'fruit' ? ['Plum', 'Pear'] : ['Plum']
    assert.equal((await answer(selected)).status, 204)
    assert.equal((await answer(selected)).status, 409)
    previous = question.id
  }
  assert.equal((await until(s => !s.chat.active)).rounds.at(-1).items.at(-1).text, 'complete')
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#local-agent-conversations
test('Codex history checks membership and workspace before resuming without replay', { timeout: 30000 }, async t => {
  const token = crypto.randomUUID().replaceAll('-', '')
  const { call, until, workspace, root, origin } = await launch(t, 'codex', async function historyPeer() {
    const { createInterface } = await import('node:readline')
    const { default: check } = await import('node:assert/strict')
    const send = frame => console.log(JSON.stringify(frame))
    let resumed = false
    for await (const line of createInterface({ input: process.stdin })) {
      const { id, method, params } = JSON.parse(line)
      const reply = result => send({ id, result })
      if (method === 'initialize') reply({})
      else if (method === 'initialized') continue
      else if (method === 'skills/list') reply({ data: [] })
      else if (method === 'thread/list') {
        check.equal(params.archived, false)
        const row = { id: 'pear', name: 'Pear', cwd: process.cwd(), updatedAt: 123 }
        reply(params.cursor ? { data: [row, { ...row, id: 'seed', parentThreadId: 'pear' }] }
          : { data: [{ ...row, id: 'plum', cwd: row.cwd + '/other' }], nextCursor: 'p2' })
      } else if (method === 'thread/turns/list') {
        check.equal(params.sortDirection, 'asc')
        reply(params.cursor ? { data: [{ items: [{ type: 'agentMessage', text: 'green' }] }] }
          : { data: [{ items: [{ type: 'userMessage', content: [{ type: 'text', text: 'color?' }] },
            { type: 'commandExecution', text: 'ignore' }] }], nextCursor: 'more' })
      } else if (method === 'thread/resume') {
        check.equal(params.threadId, 'pear')
        check.equal(params.sandbox, 'read-only')
        resumed = true
        reply({ thread: { id: 'pear' } })
      } else if (method === 'turn/start') {
        check.ok(resumed)
        check.equal(params.threadId, 'pear')
        check.deepEqual(params.input.map(i => i.text), ['size?'])
        reply({ turn: { id: 'next' } })
        const frame = { threadId: 'pear', turnId: 'next' }
        send({ method: 'item/completed', params: { ...frame, item: { id: 'a', type: 'agentMessage', text: 'small' } } })
        send({ method: 'turn/completed', params: { ...frame, turn: { id: 'next', status: 'completed' } } })
      } else check.fail(method)
    }
  }, undefined, token)
  const route = 'history/codex/threads'
  const groups = await (await call(route)).json()
  assert.deepEqual(groups.map(g => g.path), [path.join(workspace, 'other'), workspace])
  assert.deepEqual(groups.flatMap(g => g.threads.map(t => t.id)), ['plum', 'pear'])
  const open = id => call(route + '/' + id + '/open', {})
  assert.equal((await open('archived')).status, 409)
  const preview = await (await open('plum')).json()
  assert.equal(preview.id, undefined)
  assert.deepEqual(preview.rows.map(i => i.text), ['color?', 'green'])
  await mkdir(path.join(workspace, 'other'))
  assert.deepEqual(await (await call(route + '/import', [{ id: 'plum', path: groups[0].path }])).json(), {})
  const batch = selected => fetch(origin + '/heron-ai-host/workspaces/history/codex', {
    method: 'POST', headers: { authorization: 'Bearer ' + token, 'content-type': 'application/json' },
    body: JSON.stringify(selected), signal: t.signal
  }).then(response => response.json())
  assert.deepEqual(await batch([{ id: 'plum', path: workspace }, { id: 'archived', path: workspace }]), {})
  const saved = await batch(groups.map(g => ({ id: g.threads[0].id, path: g.path })))
  assert.deepEqual(Object.keys(saved).sort(), ['pear', 'plum'])
  const catalog = await (await call('bootstrap')).json()
  assert.equal(catalog.chats.filter(c => c.historySource === 'codex' && c.historyThread && !c.blank).length, 2)
  for (const [thread, key] of Object.entries(saved)) {
    const record = JSON.parse(await readFile(path.join(root, 'maf', 'web', 'chats', key + '.json')))
    assert.equal(record.externalSession, thread)
    assert.equal(record.updated, 123000)
    assert.deepEqual(record.seed.map(m => m.text), ['color?', 'green'])
    assert.ok(catalog.workspaces.some(w => w.path === record.workspace))
  }
  const { id } = await (await open('pear')).json()
  assert.equal(id, saved.pear)
  assert.equal((await (await open('pear')).json()).id, id)
  const chat = 'chats/' + id
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'size?' })).status, 202)
  const state = await until(s => s.rounds.at(-1)?.status === 'completed', false, chat)
  assert.equal(state.rounds.at(-1).items.at(-1).text, 'small')
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#local-agent-conversations
for (const source of ['cursor', 'agy']) test('ACP history resumes ' + source + ' with only the new prompt', { timeout: 30000 }, async t => {
  const { call, until, workspace, root } = await launch(t, 'acp', async function historyPeer() {
    const { createInterface } = await import('node:readline')
    const { default: check } = await import('node:assert/strict')
    const sessionId = 'orchard'
    const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
    const say = (role, text) => send({ method: 'session/update', params: { sessionId,
      update: { sessionUpdate: role + '_message_chunk', content: { type: 'text', text } } } })
    let listed = false, loaded = false
    for await (const line of createInterface({ input: process.stdin })) {
      const { method, params, id } = JSON.parse(line)
      const reply = result => send({ id, result })
      if (method === 'initialize') reply({ protocolVersion: 1,
        agentCapabilities: { loadSession: true, sessionCapabilities: { list: {} } } })
      else if (method === 'session/list') {
        listed = true
        reply({ sessions: [{ sessionId, cwd: process.cwd(), title: 'Orchard', updatedAt: '2025-01-01T00:00:00Z' }] })
      } else if (method === 'session/load') {
        check.equal(params.sessionId, sessionId)
        check.equal(params.cwd, process.cwd())
        loaded = true
        say('user', 'color?')
        say('agent', 'green')
        reply({ models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture', name: 'Fixture' }] } })
      } else if (method === 'session/prompt') {
        check.ok(loaded && !listed)
        check.equal(params.sessionId, sessionId)
        check.deepEqual(params.prompt.map(i => i.text), ['size?'])
        say('agent', 'small')
        reply({ stopReason: 'end_turn' })
      } else check.fail(method)
    }
  }, source)
  const route = 'history/' + source + '/threads'
  assert.deepEqual((await (await call('bootstrap')).json()).historySources.map(s => s.id), [source])
  assert.equal((await call('history/' + (source === 'cursor' ? 'agy' : 'cursor') + '/threads')).status, 409)
  for (const header of ['x-heron-workspace', 'x-dsh-model-grant']) {
    const headers = { [header]: 'fixture' }
    assert.deepEqual((await (await call('bootstrap', undefined, headers)).json()).historySources, [])
    assert.equal((await call(route, undefined, headers)).status, 403)
  }
  const [group] = await (await call(route)).json()
  assert.equal(group.path, workspace)
  assert.deepEqual(group.threads.map(row => row.id), ['orchard'])
  const save = directory => call(route + '/import', [{ id: 'orchard', path: directory }]).then(r => r.json())
  assert.deepEqual(await save(workspace + '-other'), {})
  const { orchard } = await save(workspace)
  assert.ok(orchard)
  assert.deepEqual(await save(workspace), { orchard })
  const chat = 'chats/' + orchard
  const saved = JSON.parse(await readFile(path.join(root, 'maf', 'web', chat + '.json')))
  assert.equal(saved.historySource, source)
  assert.equal(saved.readOnly, true)
  assert.equal(saved.externalSession, 'orchard')
  assert.deepEqual(saved.seed.map(item => item.text), ['color?', 'green'])
  const summary = (await (await call('bootstrap')).json()).chats.find(c => c.id === orchard)
  assert.equal(summary.historyThread, 'orchard')
  assert.equal(summary.historySource, source)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'size?' })).status, 202)
  const state = await until(s => s.rounds.at(-1)?.status === 'completed', false, chat)
  assert.deepEqual(state.rounds.at(-1).items.filter(i => i.role === 'assistant').map(i => i.text), ['small'])
})

// The mock manager speaks real MCP to the product bridge. Workers have no orchestration server.
async function managerPeer() {
  const { spawn } = await import('node:child_process')
  const { createInterface } = await import('node:readline')
  const send = message => console.log(JSON.stringify({ jsonrpc: '2.0', ...message }))
  let server
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') reply({ protocolVersion: 1, agentCapabilities: { promptCapabilities: { image: true } } })
    if (method === 'skills/list') reply({ data: [{ skills: [
      { name: 'pear', description: 'Native skill', enabled: true, path: 'fixture-skill' },
      { name: 'disabled', description: 'Disabled skill', enabled: false, path: 'inactive-skill' },
    ] }] })
    if (method === 'thread/start' || method === 'session/new') {
      server = params.config?.mcp_servers?.heron ?? params.mcpServers?.find(server => server.name === 'heron')
      reply({ thread: { id: 'a' }, sessionId: 'a', models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
      if (method === 'session/new') send({ method: 'session/update', params: { sessionId: 'a', update: {
        sessionUpdate: 'available_commands_update', availableCommands: [{ name: 'pear', description: 'Native command' }],
      } } })
    }
    if (method !== 'session/prompt' && method !== 'turn/start') continue
    const blocks = params.input ?? params.prompt
    let text = 'worker'
    if (blocks[0].text.startsWith('/pear') || blocks[0].text.startsWith('$pear')) {
      text = JSON.stringify({ leading: blocks[0].text.split('\n')[0],
        skill: blocks.find(b => b.type === 'skill') ?? null, orchestration: Boolean(server),
        context: blocks.some(b => b.text?.includes('Use the heron MCP tools for delegation')) })
    } else if (blocks.some(b => b.text?.includes('[Heron orchestration skill]'))) {
      if (!server) throw Error('missing orchestration server')
      const relay = spawn(server.command, server.args, { windowsHide: true })
      const lines = createInterface({ input: relay.stdout })[Symbol.asyncIterator]()
      const rpc = async (id, method, params) => {
        relay.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n')
        if (!id) return
        for (;;) {
          const msg = JSON.parse((await lines.next()).value)
          if (msg.id === id) return msg.result
        }
      }
      await rpc(1, 'initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'test', version: '1' } })
      await rpc(undefined, 'notifications/initialized', {})
      const { tools } = await rpc(2, 'tools/list', {})
      if (blocks[0].text.includes('delegate to orchard API')) {
        const call = (id, name, args) => rpc(id, 'tools/call', { name, arguments: args })
        const unwrap = value => value.structuredContent ?? JSON.parse(value.content[0].text)
        const { targets: [target] } = unwrap(await call(3, 'ListAgentTargets', { query: 'orchard API' }))
        const started = await call(4, 'Spawn', { task: 'inspect peach', target: target.execution.id })
        const waited = await call(5, 'Wait', { taskId: unwrap(started) })
        text = JSON.stringify(unwrap(waited))
      } else {
        const result = await rpc(3, 'tools/call', { name: 'Fanout', arguments: { agents: ['researcher', 'researcher'], task: 'mock' } })
        text = JSON.stringify({ names: tools.map(t => t.name), ok: JSON.stringify(result).includes('worker'),
          history: blocks[0].text.includes('Historical tool activity'), doc: blocks.some(b => b.text?.includes('orchid')),
          picture: blocks.some(b => b.type === 'image' && (params.input ? b.url === 'data:image/png;base64,AQID' : b.data === 'AQID' && b.mimeType === 'image/png')) })
      }
      relay.stdin.end()
    }
    if (params.input) {
      reply({ turn: { id: 't' } })
      const event = (method, data) => send({ method, params: { threadId: 'a', turnId: 't', ...data } })
      event('item/agentMessage/delta', { itemId: 'm', delta: text })
      event('turn/completed', { turn: { id: 't', status: 'completed' } })
    } else {
      send({ method: 'session/update', params: { sessionId: 'a', update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } })
      reply({ stopReason: 'end_turn' })
    }
  }
}

for (const protocol of ['codex', 'acp']) test(protocol + ' manager delegates via MCP and forks with attachments and tool evidence', {
  timeout: 30000
}, async t => {
  const { call, chat, until } = await launch(t, protocol, managerPeer)
  assert.ok((await call(chat + '/configuration', { orchestrate: true })).ok)
  const files = [{ name: 'sample', mediaType: 'image/png', base64: 'AQID' },
    { name: 'note', mediaType: 'text/plain', base64: Buffer.from('orchid').toString('base64') }]
  async function check(target, fork) {
    assert.equal((await call(target + '/turns', { id: crypto.randomUUID(), text: 'sample', files: fork ? [] : files })).status, 202)
    const state = await until(s => !s.chat.active, true, target)
    const round = state.rounds.at(-1)
    assert.equal(round.status, 'completed', JSON.stringify(round.items))
    const answer = JSON.parse(round.items.find(i => i.role === 'assistant').text)
    assert.ok(['Fanout', 'GroupChat', 'Spawn', 'Wait', 'ListAgentTargets', 'Handoff'].every(name => answer.names.includes(name)))
    assert.deepEqual([answer.ok, answer.history, answer.doc, answer.picture], [true, fork, true, true])
    assert.equal(round.items.filter(i => i.text === 'researcher' && i.status === 'completed').length, 2)
    assert.ok(!JSON.stringify(state).includes('AQID'))
  }
  await check(chat, false)
  const fork = await (await call(chat + '/fork', {})).json()
  await check('chats/' + fork.id, true)
})

async function nativeHandoffPeer() {
  const { spawn } = await import('node:child_process')
  const { readFileSync, writeFileSync } = await import('node:fs')
  const { createInterface } = await import('node:readline')
  const send = message => console.log(JSON.stringify({ jsonrpc: '2.0', ...message }))
  let relay, server, thread, resume = false, isCodex
  let begin
  const stopped = 'original-interrupted'
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params, result } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') reply({ protocolVersion: 1, agentCapabilities: { loadSession: true } })
    if (['thread/start', 'thread/resume', 'session/new', 'session/load'].includes(method)) {
      isCodex = method.startsWith('thread/')
      resume = method.endsWith('/resume') || method.endsWith('/load')
      server = params.config?.mcp_servers?.heron ?? params.mcpServers?.find(server => server.name === 'heron')
      if (resume && isCodex && server) throw Error('solo follow-up unexpectedly retained manager tools')
      if (resume && !isCodex && !params.mcpServers?.some(server => server.name === 'heron_workspace'))
        throw Error('read-only receiver lost workspace tools')
      thread = resume ? params.threadId ?? params.sessionId : server ? 'original' : 'receiver'
      reply({ thread: { id: thread }, sessionId: thread, models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
    }
    if (method === 'turn/interrupt' || method === 'session/cancel') {
      if ((params.threadId ?? params.sessionId) === 'original') writeFileSync(stopped, 'yes')
      relay?.stdin.end()
      if (id != null) reply({})
    }
    if (id === 'stale-approval') {
      if (result?.action !== 'decline') throw Error('stale approval was not denied')
      send({ id: 'external-approval', method: 'mcpServer/elicitation/request', params: { threadId: thread, turnId: 'turn',
        serverName: 'orchard', mode: 'form', message: 'List fruit?', requestedSchema: { type: 'object', properties: {} } } })
    }
    if (id === 'external-approval') {
      if (result?.action !== 'accept') throw Error('external MCP approval did not reach the peer')
      send({ id: 'handoff-approval', method: 'mcpServer/elicitation/request', params: { threadId: thread, turnId: 'turn',
        serverName: 'heron', mode: 'form', message: 'Allow Handoff?', requestedSchema: { type: 'object', properties: {} } } })
    }
    if (id === 'handoff-approval' && result?.action === 'accept') begin?.()
    if (method !== 'turn/start' && method !== 'session/prompt') continue
    if (isCodex) reply({ turn: { id: 'turn' } })
    const finish = text => {
      if (isCodex) {
        send({ method: 'item/agentMessage/delta', params: { threadId: thread, turnId: 'turn', itemId: 'final', delta: text } })
        send({ method: 'turn/completed', params: { threadId: thread, turn: { id: 'turn', status: 'completed' } } })
      } else {
        send({ method: 'session/update', params: { sessionId: thread, update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } })
        reply({ stopReason: 'end_turn' })
      }
    }
    if (resume) {
      const stoppedOriginal = readFileSync(stopped, 'utf8') === 'yes'
      finish(thread === 'receiver' && stoppedOriginal ? 'continued receiver' : 'wrong thread')
    } else if ((params.input ?? params.prompt)[0].text.includes('Handoff assignment to perform now:')) {
      const input = (params.input ?? params.prompt)[0].text
      finish(input.includes('Handoff assignment to perform now:\nreceive pear') ? 'received pear' : 'wrong assignment')
    } else {
      // Keep the original turn open even after Handoff returns. The host has to interrupt it.
      begin = () => {
        relay = spawn(server.command, server.args, { windowsHide: true })
        const lines = createInterface({ input: relay.stdout })
        const call = (id, method, params) => relay.stdin.write(JSON.stringify({ jsonrpc: '2.0', id, method, params }) + '\n')
        lines.on('line', raw => {
          const response = JSON.parse(raw)
          if (response.id !== 1) return
          call(undefined, 'notifications/initialized', {})
          call(2, 'tools/call', { name: 'Handoff', arguments: { agent: 'reviewer', task: 'receive pear' } })
        })
        call(1, 'initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'test', version: '1' } })
      }
      if (isCodex) {
        const rules = params.approvalPolicy?.granular
        if (!rules?.mcp_elicitations || rules.sandbox_approval || rules.request_permissions) throw Error('incorrect read-only approval policy')
        send({ id: 'stale-approval', method: 'mcpServer/elicitation/request', params: { threadId: thread, turnId: 'expired',
          serverName: 'untrusted', mode: 'form', message: 'Allow another server?', requestedSchema: { type: 'object', properties: {} } } })
      } else begin()
    }
  }
  relay?.kill()
}

// Anchor: Docs/architecture/ARCHITECTURE.md
for (const [protocol, permission] of [['codex', 'read-only'], ['acp', 'read-only'], ['codex', 'danger-full-access']])
test(protocol + ' native Handoff stops the old turn and resumes the receiving thread (' + permission + ')', {
  timeout: 30000
}, async t => {
  const { call, chat, until } = await launch(t, protocol, nativeHandoffPeer)
  assert.ok((await call(chat + '/configuration', { orchestrate: true, permission,
    ...(permission === 'danger-full-access' ? { confirmFullAccess: true } : {}) })).ok)
  for (const [text, expected] of [['transfer now', 'received pear'], ['next', 'continued receiver']]) {
    if (text === 'next' && protocol === 'codex') assert.ok((await call(chat + '/configuration', { orchestrate: false })).ok)
    const id = crypto.randomUUID()
    assert.equal((await call(chat + '/turns', { id, text, permission })).status, 202)
    const settle = s => s.rounds.some(round => round.id === id && round.status !== 'running')
    let state = await until(s => s.pending || settle(s), true)
    if (protocol === 'codex' && permission === 'read-only' && text === 'transfer now') {
      assert.equal(state.pending?.tool, 'codex__mcp')
      assert.match(state.pending.arguments, /\[orchard\] List fruit/)
      const challenge = state.pending.id
      assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge, allow: true })).status, 204)
      state = await until(s => (s.pending && s.pending.id !== challenge) || settle(s), true)
      assert.equal(state.pending?.tool, 'codex__heron')
    }
    if (state.pending) {
      assert.equal(protocol, 'codex')
      assert.equal(permission, 'read-only')
      assert.equal(state.pending.tool, 'codex__heron')
      assert.match(state.pending.arguments, /Allow Handoff/)
      assert.equal((await call(chat + '/turns/' + id + '/approve', { challenge: state.pending.id, allow: true })).status, 204)
      state = await until(settle, true)
    }
    const round = state.rounds.find(r => r.id === id)
    assert.equal(round.status, 'completed', JSON.stringify(round.items))
    assert.equal(round.owner, 'reviewer')
    assert.equal(round.items.filter(item => item.role === 'assistant').at(-1).text, expected)
  }
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
for (const provider of ['codex', 'agy', 'cursor']) test(provider + ' lists and preserves native skill or command in orchestrated turns', { timeout: 30000 }, async t => {
  const codex = provider === 'codex'
  const { call, chat, until } = await launch(t, codex ? 'codex' : 'acp', managerPeer, provider)
  assert.ok((await call(chat + '/configuration', { orchestrate: true })).ok)
  const catalog = await call(chat + '/commands?interactive=true')
  assert.equal(catalog.status, 200)
  assert.deepEqual(await catalog.json(), [{ name: 'pear', description: codex ? 'Native skill' : 'Native command' }])
  assert.equal((await call(chat + '/commands?interactive=true', undefined, { 'X-Forwarded-For': '192.0.2.1' })).status, 403)
  assert.equal((await until(() => true)).rounds.length, 0)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: '/pear task' })).status, 202)
  const round = (await until(s => !s.chat.active)).rounds.at(-1)
  const answer = JSON.parse(round.items.find(item => item.role === 'assistant').text)
  assert.deepEqual(answer, { leading: codex ? '$pear task' : '/pear task',
    skill: codex ? { type: 'skill', name: 'pear', path: 'fixture-skill' } : null, orchestration: true, context: true })
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a native manager can delegate to a registered API model without reusing its own executor', { timeout: 30000 }, async t => {
  const requests = []
  const server = createServer(async (req, res) => {
    let body = ''
    for await (const chunk of req) body += chunk
    requests.push(JSON.parse(body))
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    for (const [delta, finish_reason] of [[{ role: 'assistant', content: 'api child result' }, null], [{}, 'stop']]) {
      res.write('data: ' + JSON.stringify({ id: 'mock', object: 'chat.completion.chunk', created: 1,
        model: 'orchard-api', choices: [{ index: 0, delta, finish_reason }] }) + '\n\n')
    }
    res.end('data: [DONE]\n\n')
  }).listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => { server.closeAllConnections(); server.close() })
  const { call, chat, until } = await launch(t, 'acp', managerPeer)
  const registered = await call('models', { provider: 'orchard', model: 'orchard-api', api: 'openai-completions',
    endpoint: `http://127.0.0.1:${server.address().port}/v1` })
  assert.ok(registered.ok)
  const { id: target } = await registered.json()
  assert.ok((await call(chat + '/configuration', { orchestrate: true })).ok)
  const before = (await until(() => true)).chat.model
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'delegate to orchard API' })).status, 202)
  const state = await until(s => !s.chat.active, true)
  const round = state.rounds.at(-1)
  assert.equal(round.status, 'completed', JSON.stringify(round.items))
  assert.equal(state.chat.model, before)
  assert.deepEqual(requests.filter(row => row.messages.some(message => message.content === 'inspect peach')).map(row => row.model), ['orchard-api'])
  const { messages: [reply] } = JSON.parse(round.items.find(i => i.role === 'assistant').text)
  assert.equal(reply.text, 'api child result')
  assert.deepEqual(reply.execution, { id: target, provider: 'orchard', model: 'orchard-api' })
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
test('Codex scopes child approvals, acknowledges concurrent steering and resumes the exact thread for cancellation', {
  timeout: 30000
}, async t => {
  const { chat, call, until, workspace } = await launch(t, 'codex', peer)
  const first = crypto.randomUUID(), second = crypto.randomUUID()
  const turns = chat + '/turns', route = turns + '/' + first
  assert.deepEqual(await (await call(chat + '/commands')).json(), [{ name: 'pick', description: 'Pick fruit' }])
  assert.equal((await call(turns, { id: first, text: '/pick first' })).status, 202)
  const { pending } = await until(s => s.pending)
  assert.match(pending.child.name, /^Codex picker · [A-F0-9]{8}$/)
  assert.equal(JSON.parse(pending.arguments).command, 'mock picker')
  const mismatch = { target: 'main', text: 'mismatch', requestId: crypto.randomUUID() }
  assert.equal((await call(route + '/steer', mismatch)).status, 409)
  assert.equal((await call(route + '/steer', mismatch)).status, 204)
  const steer = { target: 'main', text: 'sort', requestId: crypto.randomUUID() }
  assert.equal((await call(route + '/steer', steer)).status, 204)
  assert.equal((await call(turns, { id: second, text: 'second', mode: 'queue' })).status, 202)
  assert.equal((await call(route + '/approve', { challenge: pending.id, allow: true })).status, 204)
  const next = await until(s => s.chat.active === second && s.pending)
  assert.notEqual(next.pending.id, pending.id)
  assert.equal(next.rounds.at(-1).items.find(i => i.role === 'native-compaction').status, 'running')
  assert.equal((await call(turns + '/' + second + '/cancel', {})).status, 204)
  await until(s => !s.chat.active)
  const { rounds } = await until(() => true)
  assert.deepEqual(rounds.map(r => r.status), ['completed', 'cancelled'])
  const compacted = rounds.flatMap(r => r.items.filter(i => i.role === 'native-compaction'))
  assert.deepEqual(compacted.map(i => i.status), ['completed', 'interrupted'])
  assert.ok(compacted.every(i => i.started > 0 && i.ended >= i.started && i.text === ''))
  const command = rounds[0].items.find(m => m.id?.endsWith('/pick'))
  assert.equal(command.status, 'completed')
  assert.equal(command.toolInput, null)
  assert.deepEqual(command.terminal, { command: 'echo fruit', cwd: null, output: 'fruit\napi_key="***"\n', exitCode: 0 })
  const crashed = rounds[0].items.find(m => m.id?.endsWith('/crash'))
  assert.equal(crashed.status, 'failed')
  assert.equal(crashed.terminal.exitCode, -1073741510)
  assert.ok(rounds.every(round => !round.items.some(item => /^(?:codex|acp)__/.test(item.text))))
  const search = rounds[0].items.find(m => m.id?.endsWith('/lookup'))
  assert.equal(search.text, 'Codex · web_search · pear')
  assert.ok(rounds[0].started <= search.started && search.started <= search.ended && search.ended <= rounds[0].ended)
  const page = rounds[0].items.find(m => m.id?.endsWith('/page'))
  assert.equal(page.text, 'Codex · web_fetch · https://example.org/fruit')
  assert.equal(page.started, null)
  assert.doesNotMatch(JSON.stringify(rounds), /fixture-only/)
  assert.deepEqual(rounds[0].items.filter(m => m.role === 'assistant').map(m => [m.id, m.phase, m.text]), [
    ['p', 'commentary', 'fruit'], ['q', 'partial_answer', 'two'], ['m', 'final_answer', 'fruit'],
  ])
  const edited = rounds[0].items.find(i => i.text === 'Codex · 文件修改 · fruit.txt')
  assert.match(edited.detail, /tree\/fruit\.txt.*\+2 \/ -1.*原 4 → 新 4/)
  assert.deepEqual(edited.patch, {
    diffs: [{ path: 'tree/fruit.txt', from: null, oldStart: 4, newStart: 4, lines: ['-old-fruit', '+pear', '+plum'] }],
    added: 2, removed: 1, truncated: false,
  })
  assert.equal(await readFile(path.join(workspace, 'interrupted'), 'utf8'), 'second')
})

// Every new process starts with a different default. Never prompt until the
// advertised model ID was negotiated. A load replay is not a new assistant delta.
async function acpPeer() {
  const { createInterface } = await import('node:readline')
  const check = (await import('node:assert/strict')).default
  const sessionId = 'fruit'
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  const config = currentValue => ({ configOptions: [{ id: 'picker', category: 'model',
    currentValue, options: [{ name: 'fixture', value: 'fruit[variant=ripe]' }] }] })
  let ready = false, loaded = false, pending, injected = false
  const say = text => send({ method: 'session/update', params: { sessionId,
    update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } } } })
  const compact = (update, sid = sessionId) => send({ method: 'session/update', params: { sessionId: sid,
    update: { sessionUpdate: 'compaction_update', compactionId: 'tree', ...update } } })
  let canCompact = false
  for await (const line of createInterface({ input: process.stdin })) {
    const { method, id, params, result } = JSON.parse(line)
    const respond = result => send({ id, result })
    if (method === 'initialize') canCompact = !!params.clientCapabilities.session?.compaction
    if (method === 'initialize') respond({ protocolVersion: 1, agentCapabilities: { loadSession: true },
      _meta: { steering: { supported: true, idleBehavior: 'promptRequired' } } })
    if (method === 'session/new') {
      respond({ sessionId, ...config('unrelated') })
      for (const sid of ['foreign', sessionId]) send({ method: 'session/update', params: { sessionId: sid,
        update: { sessionUpdate: 'available_commands_update', availableCommands: [
          { name: sid === sessionId ? 'orchard' : 'other', description: 'Fruit' }, { name: 'orchard' }, { name: 'invalid name' },
        ] } } })
    }
    if (method === 'session/load') {
      check.equal(params.sessionId, sessionId)
      loaded = true
      say('old-replay')
      compact({ status: 'completed', compactionId: 'old' })
      respond(config('unrelated'))
    }
    if (method === 'session/set_config_option') {
      check.deepEqual(params, { sessionId, configId: 'picker', value: 'fruit[variant=ripe]' })
      ready = true
      respond(config(params.value))
    }
    if (method === 'session/prompt') {
      check.ok(ready)
      check.equal(params.prompt[0].text, loaded ? 'next' : 'begin')
      if (loaded) { say('plum'); respond({ stopReason: 'end_turn' }); continue }
      check.ok(canCompact)
      compact({ status: 'in_progress', compactionId: 'other' }, 'foreign')
      compact({ sessionUpdate: 'compaction_summary_chunk', content: { type: 'text', text: 'seed' } })
      compact({ status: 'in_progress', summary: [{ type: 'text', text: 'apple' }] })
      compact({ sessionUpdate: 'compaction_summary_chunk', content: { type: 'text', text: ' tree' } })
      compact({ status: 'completed' })
      compact({ compactionId: 'leaf', status: 'failed', error: 'sample failure' })
      compact({ compactionId: 'bud', status: 'cancelled' })
      pending = id
      for (const update of [
        { sessionUpdate: 'tool_call', kind: 'read', title: 'Reading fruit', rawInput: { secret: 'fixture-only' } },
        { sessionUpdate: 'tool_call_update', status: 'completed' },
      ]) send({ method: 'session/update', params: { sessionId, update: { toolCallId: 'fruit', ...update } } })
      const baseLines = Array.from({ length: 14 }, (_, idx) => `line-${idx + 1}`)
      const nextLines = [...baseLines]
      nextLines[0] = 'apple'
      nextLines[13] = 'token="fixture-only"'
      for (const update of [
        { sessionUpdate: 'tool_call', kind: 'edit', locations: [{ path: 'tree/fruit.txt' }] },
        { sessionUpdate: 'tool_call_update', content: [{ type: 'diff', path: 'tree/fruit.txt', oldText: baseLines.join('\n'), newText: nextLines.join('\n') }] },
        { sessionUpdate: 'tool_call_update', status: 'completed' },
      ]) send({ method: 'session/update', params: { sessionId, update: { toolCallId: 'edit', ...update } } })
      for (const update of [
        { sessionUpdate: 'tool_call', kind: 'execute', title: 'Git status check', rawInput: { CommandLine: 'git status' } },
        { sessionUpdate: 'tool_call_update', status: 'completed',
          rawOutput: 'Command exited with code 0.\n\nCommand output:\nOn branch master\ntoken="fixture-only"\n' },
        { sessionUpdate: 'tool_call_update', status: 'completed', rawOutput: { stdout: '', stderr: '', exitCode: 0 } },
      ]) send({ method: 'session/update', params: { sessionId, update: { toolCallId: 'cmd', ...update } } })
      for (const update of [
        { sessionUpdate: 'tool_call', kind: 'search', title: '"pear" on Web' },
        { sessionUpdate: 'tool_call_update', status: 'completed' },
        { sessionUpdate: 'tool_call_update', content: [{ type: 'content',
          content: { type: 'resource_link', name: 'Pear', uri: 'https://example.org/pear?key=fixture-only' } }] },
      ]) send({ method: 'session/update', params: { sessionId, update: { toolCallId: 'web', ...update } } })
      send({ id: 'choice', method: 'session/request_permission', params: { sessionId,
        toolCall: { toolCallId: 't', kind: 'read', title: 'fixture-only' },
        options: [{ kind: 'allow_always', optionId: 'all' }, { kind: 'allow_once', optionId: 'once' }] } })
    }
    if (method === '_session/steering') {
      check.equal(params.sessionId, sessionId)
      check.equal(params.prompt[0].text, 'adjust')
      injected = true
      respond({ outcome: 'injected' })
    }
    if (id === 'choice') {
      check.ok(injected)
      check.equal(result.outcome.optionId, 'once')
      say('apple')
      send({ id: pending, result: { stopReason: 'end_turn' } })
    }
  }
}

async function promptSteeringPeer() {
  const { createInterface } = await import('node:readline')
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  const sessionId = 'sample'
  let previous, count = 0, loaded = false, effort = 'low'
  const options = () => ({ sessionId, configOptions: [
    { id: 'picker', category: 'model', currentValue: 'fixture', options: [{ name: 'fixture', value: 'fixture' }] },
    { id: 'effort', category: 'reasoning', currentValue: effort },
  ] })
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params } = JSON.parse(line)
    if (method === 'initialize') send({ id, result: { protocolVersion: 1, agentCapabilities: { loadSession: true },
      agentInfo: { name: 'Antigravity ACP Server' } } })
    if (method === 'session/new') send({ id, result: options() })
    if (method === 'session/load' && params.sessionId === sessionId) { loaded = true; send({ id, result: options() }) }
    if (method === 'session/set_config_option' && params.configId === 'effort') {
      effort = params.value
      send({ id, result: options() })
    }
    if (method !== 'session/prompt') continue
    if (previous !== undefined) send({ id: previous, result: { stopReason: 'end_turn' } })
    previous = id
    if (!loaded && ++count !== 3) continue
    send({ method: 'session/update', params: { sessionId, update: { sessionUpdate: 'agent_message_chunk',
      content: { type: 'text', text: effort + ':' + params.prompt.at(-1).text } } } })
    send({ id, result: { stopReason: 'end_turn' } })
  }
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
test('native ACP follow-ups hand over the reply ID without completing the parent turn or duplicating queued input', {
  timeout: 30000
}, async t => {
  const { chat, call, until } = await launch(t, 'acp', promptSteeringPeer)
  const permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { permission, confirmFullAccess: true })).ok)
  const messages = ['red', 'green', 'blue'].map(text => ({ text, permission, mode: 'queue', id: crypto.randomUUID() }))
  assert.equal((await call(chat + '/turns', messages[0])).status, 202)
  const first = await until(s => s.chat.canSteer)
  const configure = patch => call(chat + '/configuration', { model: first.chat.model, ...patch })
  assert.equal((await configure({ permission: 'read-only' })).status, 409)
  const saved = await configure({ effort: 'high' })
  assert.equal(saved.status, 200)
  assert.equal((await saved.json()).active, messages[0].id)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), permission, mode: 'queue', text: 'gold' })).status, 202)
  for (const message of messages.slice(1)) {
    assert.equal((await call(chat + '/turns', message)).status, 202)
    const response = await call(chat + '/queue/' + message.id, { kind: 'steer' })
    assert.equal((await response.json()).errorCode, null)
  }
  const { chat: summary } = await until(s => !s.chat.active)
  assert.equal(summary.queued.length, 0)
  assert.equal(summary.permission, permission)
  const { rounds } = await until(() => true)
  assert.equal(rounds.length, 2)
  assert.deepEqual(rounds[0].items.map(item => item.role), ['user', 'user', 'user', 'assistant'])
  assert.deepEqual(rounds[0].items.slice(0, 3).map(item => item.id), messages.map(item => item.id))
  assert.equal(rounds[0].items.at(-1).text, 'low:blue')
  assert.equal(rounds[1].items.at(-1).text, 'high:gold')
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
test('ACP negotiates a model on new and load, processes steering during approval and suppresses replay', {
  timeout: 30000
}, async t => {
  const { chat, call, until } = await launch(t, 'acp', acpPeer, 'agy')
  assert.deepEqual(await (await call(chat + '/commands')).json(), [])
  assert.deepEqual(await (await call(chat + '/commands?interactive=true')).json(), [{ name: 'orchard', description: 'Fruit' }])
  const first = crypto.randomUUID()
  const turns = chat + '/turns', route = turns + '/' + first
  assert.equal((await call(turns, { id: first, text: 'begin' })).status, 202)
  const { pending } = await until(s => s.pending)
  assert.equal((await call(route + '/steer', { requestId: crypto.randomUUID(), target: 'main', text: 'adjust' })).status, 204)
  assert.equal((await call(turns, { id: crypto.randomUUID(), mode: 'queue', text: 'next' })).status, 202)
  assert.equal((await call(route + '/approve', { challenge: pending.id, allow: true })).status, 204)
  await until(s => !s.chat.active)
  const { rounds } = await until(() => true)
  assert.deepEqual(rounds.map(r => r.status), ['completed', 'completed'])
  assert.deepEqual(rounds.flatMap(r => r.items.filter(m => m.role === 'assistant').map(m => m.text)), ['apple', 'plum'])
  const markers = rounds.flatMap(r => r.items.filter(i => i.role === 'native-compaction'))
  assert.deepEqual(markers.map(i => [i.status, i.text]), [['completed', 'apple tree'], ['failed', ''], ['interrupted', '']])
  assert.ok(markers[0].started > 0 && markers[0].ended >= markers[0].started)
  assert.equal(markers[1].started, null)
  const edited = rounds[0].items.find(i => i.text === 'ACP · edit · fruit.txt')
  assert.equal(edited.status, 'completed')
  assert.equal(edited.patch.added, 2)
  assert.equal(edited.patch.removed, 2)
  assert.equal(edited.patch.diffs.length, 2)
  assert.equal(edited.patch.diffs[0].oldStart, 1)
  assert.ok(edited.patch.diffs[0].lines.includes('-line-1') && edited.patch.diffs[0].lines.includes('+apple'))
  assert.equal(edited.patch.diffs[1].oldStart, 11)
  assert.ok(edited.patch.diffs[1].lines.includes('+token="***"'))
  assert.ok(rounds[0].items.some(i => i.text === 'ACP · read · Reading fruit' && i.status === 'completed'))
  const cmd = rounds[0].items.find(i => i.text === 'ACP · execute')
  assert.equal(cmd.status, 'completed')
  assert.equal(cmd.terminal.command, 'git status')
  assert.equal(cmd.terminal.exitCode, 0)
  assert.match(cmd.terminal.output, /On branch master/)
  assert.match(cmd.terminal.output, /token="\*\*\*"/)
  assert.doesNotMatch(cmd.terminal.output, /Command exited with code/)
  const search = rounds[0].items.find(i => i.text === 'ACP · web_search · pear')
  assert.equal(search.status, 'completed')
  assert.deepEqual(JSON.parse(search.detail).sources, [{ url: 'https://example.org/pear', title: 'Pear' }])
  assert.ok(search.started >= rounds[0].started && search.ended >= search.started && search.ended <= rounds[0].ended)
  assert.doesNotMatch(JSON.stringify(rounds), /fixture-only|old-replay/)
})

async function agyFanoutPermissionPeer() {
  const { spawn } = await import('node:child_process')
  const { createInterface } = await import('node:readline')
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  let server, pending, kind
  const decisions = {}
  const askPermission = (reqId, toolCall) => send({
    id: reqId,
    method: 'session/request_permission',
    params: {
      sessionId: 's',
      toolCall,
      options: [{ kind: 'allow_once', optionId: 'allow' }, { kind: 'reject_once', optionId: 'deny' }],
    },
  })
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params, result } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') reply({ protocolVersion: 1 })
    if (method === 'session/new') {
      server = params.mcpServers?.[0]
      reply({ sessionId: 's', models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
    }
    if (method === 'session/prompt') {
      const prompt = params.prompt.map(b => b.text ?? '').join('\n')
      if (server?.name === 'heron') {
        const relay = spawn(server.command, server.args, { windowsHide: true })
        const lines = createInterface({ input: relay.stdout })[Symbol.asyncIterator]()
        const rpc = async (rid, m, p) => {
          relay.stdin.write(JSON.stringify({ jsonrpc: '2.0', ...(rid ? { id: rid } : {}), method: m, params: p }) + '\n')
          if (!rid) return
          for (;;) {
            const msg = JSON.parse((await lines.next()).value)
            if (msg.id === rid) return msg.result
          }
        }
        await rpc(1, 'initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'test', version: '1' } })
        await rpc(undefined, 'notifications/initialized', {})
        const called = await rpc(2, 'tools/call', {
          name: 'Fanout',
          arguments: { agents: ['researcher', 'researcher', 'researcher'], tasks: ['run-exec', 'run-edit', 'early-exit'] }
        })
        relay.stdin.end()
        const payload = called.structuredContent ?? JSON.parse(called.content[0].text)
        send({ method: 'session/update', params: { sessionId: 's', update: { sessionUpdate: 'agent_message_chunk',
          content: { type: 'text', text: JSON.stringify(payload) } } } })
        reply({ stopReason: 'end_turn' })
      } else {
        if (prompt.includes('early-exit')) process.exit(0)
        if (server?.name !== 'heron_workspace') throw Error('missing independent workspace MCP')
        pending = id
        kind = prompt.includes('run-edit') ? 'edit' : 'execute'
        if (kind === 'execute') {
          const relay = spawn(server.command, server.args, { windowsHide: true })
          const lines = createInterface({ input: relay.stdout })[Symbol.asyncIterator]()
          const rpc = async (rid, method, params) => {
            relay.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: rid, method, params }) + '\n')
            if (rid == null) return
            for (;;) {
              const message = JSON.parse((await lines.next()).value)
              if (message.id === rid) return message.result
            }
          }
          await rpc(1, 'initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'test', version: '1' } })
          await rpc(undefined, 'notifications/initialized', {})
          const result = await rpc(2, 'tools/call', { name: 'list_directory', arguments: { path: '.' } })
          const outside = await rpc(3, 'tools/call', { name: 'list_directory', arguments: { path: '..' } })
          const grep = await rpc(4, 'tools/call', { name: 'grep_files', arguments: { query: 'orchard-grep-hit' } })
          const grepOutside = await rpc(5, 'tools/call', { name: 'grep_files', arguments: { query: 'x', path: '..' } })
          relay.stdin.end()
          if (result.isError || !outside?.isError || !JSON.stringify(result).includes('entries')) throw Error('invalid workspace tool results')
          if (grep.isError || !grepOutside?.isError || !JSON.stringify(grep).includes('note.txt')) throw Error('invalid grep tool results')
          askPermission('perm-ws', { toolCallId: 'c-ws', kind: 'other', name: 'mcp_heron_workspace_list_directory', title: 'mcp_heron_workspace_list_directory' })
          askPermission('perm-search', { toolCallId: 'c-search', kind: 'search', title: 'grep' })
          askPermission('perm-untrusted', { toolCallId: 'c-untrusted', kind: 'other', name: 'mcp_untrusted_shell', title: 'mcp_untrusted_shell' })
        } else {
          askPermission('perm', { toolCallId: 'c1', kind, title: 'edit file' })
        }
      }
    }
    if (typeof id === 'string' && id.startsWith('perm-')) {
      decisions[id] = result.outcome.optionId
      if (Object.keys(decisions).length === 3) {
        askPermission('perm', { toolCallId: 'c1', kind, title: 'Get-ChildItem' })
      }
    }
    if (id === 'perm') {
      if (kind === 'execute' || result.outcome.optionId === 'allow') {
        const expected = kind === 'execute'
          && result.outcome.optionId === 'deny'
          && decisions['perm-ws'] === 'allow'
          && decisions['perm-search'] === 'allow'
          && decisions['perm-untrusted'] === 'deny'
        send({ method: 'session/update', params: { sessionId: 's', update: { sessionUpdate: 'agent_message_chunk',
          content: { type: 'text', text: expected ? 'listed via MCP' : kind + '-unexpected:' + JSON.stringify({ main: result.outcome.optionId, decisions }) } } } })
      }
      send({ id: pending, result: { stopReason: kind === 'edit' ? 'cancelled' : 'end_turn' } })
    }
  }
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
for (const provider of ['agy', 'cursor']) test(provider + ' read-only Fanout workers can list workspace files without inheriting shell or edit authority', {
  timeout: 30000
}, async t => {
  const { chat, call, until, workspace } = await launch(t, 'acp', agyFanoutPermissionPeer, provider)
  await writeFile(path.join(workspace, 'note.txt'), 'orchard-grep-hit\ntoken="fixture-only"\n')
  const permission = 'danger-full-access'
  assert.ok((await call(chat + '/configuration', { orchestrate: true, permission, confirmFullAccess: true })).ok)
  assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: 'check fanout', permission })).status, 202)
  const round = (await until(s => !s.chat.active)).rounds.at(-1)
  assert.equal(round.status, 'completed', JSON.stringify(round.items))
  const answer = JSON.parse(round.items.find(i => i.role === 'assistant').text)
  assert.deepEqual(answer.messages.map(m => [m.seat, m.text, m.error]), [
    [1, 'listed via MCP', undefined],
    [2, 'ACP 工具权限被拒绝，未能产出回复。', 'agent_failed'],
    [3, '外部子 Agent 进程异常退出或协议中断。', 'agent_failed'],
  ])
})

async function orchestrationContextPeer() {
  const { createInterface } = await import('node:readline')
  const send = frame => console.log(JSON.stringify({ jsonrpc: '2.0', ...frame }))
  let server, thread
  for await (const line of createInterface({ input: process.stdin })) {
    const { id, method, params } = JSON.parse(line)
    const reply = result => send({ id, result })
    if (method === 'initialize') reply({ protocolVersion: 1, agentCapabilities: { loadSession: true } })
    if (['thread/start', 'thread/resume', 'session/new', 'session/load'].includes(method)) {
      server = params.config?.mcp_servers?.heron ?? params.mcpServers?.find(s => s.name === 'heron')
      thread = params.threadId ?? params.sessionId ?? 'ctx-thread'
      reply({ thread: { id: thread }, sessionId: thread, models: { currentModelId: 'fixture', availableModels: [{ modelId: 'fixture' }] } })
    }
    if (method !== 'turn/start' && method !== 'session/prompt') continue
    const blocks = params.input ?? params.prompt
    const joined = blocks.map(b => b.text ?? '').join('\n')
    const answer = JSON.stringify({ hasServer: Boolean(server), input: joined })
    if (params.input) {
      reply({ turn: { id: 't' } })
      send({ method: 'item/agentMessage/delta', params: { threadId: thread, turnId: 't', itemId: 'm', delta: answer } })
      send({ method: 'turn/completed', params: { threadId: thread, turn: { id: 't', status: 'completed' } } })
    } else {
      send({ method: 'session/update', params: { sessionId: thread, update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: answer } } } })
      reply({ stopReason: 'end_turn' })
    }
  }
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
for (const protocol of ['codex', 'acp']) test(protocol + ' injects orchestration instructions once per session and refreshes after solo switch', {
  timeout: 30000
}, async t => {
  const { chat, call, until } = await launch(t, protocol, orchestrationContextPeer)
  const runTurn = async (orchestrate, text) => {
    assert.ok((await call(chat + '/configuration', { orchestrate })).ok)
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const round = (await until(s => !s.chat.active)).rounds.at(-1)
    assert.equal(round.status, 'completed', JSON.stringify(round.items))
    const { hasServer, input } = JSON.parse(round.items.find(i => i.role === 'assistant').text)
    return { hasServer, hasGuide: input.includes('[Heron orchestration skill]'), text: input.trim().split('\n').at(-1) }
  }
  assert.deepEqual(await runTurn(true, 'first'), { hasServer: true, hasGuide: true, text: 'first' })
  assert.deepEqual(await runTurn(true, 'second'), { hasServer: true, hasGuide: false, text: 'second' })
  assert.deepEqual(await runTurn(false, 'solo'), { hasServer: false, hasGuide: false, text: 'solo' })
  assert.deepEqual(await runTurn(true, 'back'), { hasServer: true, hasGuide: true, text: 'back' })
  assert.deepEqual(await runTurn(true, 'steady'), { hasServer: true, hasGuide: false, text: 'steady' })
})

// Anchor: Docs/architecture/ARCHITECTURE.md#会话连续性和恢复
test('Fleet membership changes keep the external thread instructions cached', { timeout: 30000 }, async t => {
  const { chat, model, call, until } = await launch(t, 'codex', orchestrationContextPeer)
  const member = async () => (await (await call('chats', { model, workspace: 'default' })).json()).id
  const first = await member()
  const fleet = await (await call('fleets', {
    action: 'create', name: 'Orchard', sessionId: chat.split('/')[1], members: [first],
  })).json()
  assert.ok(fleet.id)
  const send = async text => {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text })).status, 202)
    const round = (await until(s => !s.chat.active)).rounds.at(-1)
    return JSON.parse(round.items.find(i => i.role === 'assistant').text)
  }
  const { input } = await send('begin')
  assert.ok(input.includes('ListSessions') && !input.includes(first))
  assert.ok((await call('fleets', { action: 'add', id: fleet.id, members: [await member()] })).ok)
  assert.deepEqual(await send('continue'), { hasServer: true, input: 'continue' })
})

test('AG-UI resumes only its assigned thread, keeps credentials local and rejects incomplete SSE runs', {
  timeout: 30000
}, async t => {
  const requests = []
  const server = createServer(async (req, res) => {
    let data = ''
    for await (const chunk of req) data += chunk
    const body = JSON.parse(data)
    requests.push({ body, auth: req.headers.authorization })
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const event = value => res.write('data: ' + JSON.stringify(value) + '\r\n\r\n')
    event({ type: 'RUN_STARTED', runId: body.runId, threadId: 'assigned' })
    event({ type: 'TOOL_CALL_START', toolCallId: 'tool', toolCallName: 'sample' })
    event({ type: 'TOOL_CALL_ARGS', toolCallId: 'tool', delta: 'private-input' })
    res.write('event: TEXT_MESSAGE_CONTENT\r\ndata: {"delta":\r\ndata: "杏"}\r\n\r\n')
    // A plain EOF following a text delta must fail the turn and close its tool.
    if (requests.length === 1) {
      event({ type: 'TOOL_CALL_END', toolCallId: 'tool' })
      event({ type: 'TOOL_CALL_RESULT', toolCallId: 'tool', content: 'private-output' })
      event({ type: 'RUN_FINISHED', usage: [{ totalTokens: 10 }, { input_tokens: 2, output_tokens: 1 }] })
    }
    res.end()
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  t.after(() => { server.closeAllConnections(); server.close() })
  const { chat, call, until } = await launch(t, 'ag-ui', {
    endpoint: 'http://127.0.0.1:' + server.address().port + '/fixture', credential: 'HERON_MAF_TEST_SECRET'
  })
  const { models } = await (await call('bootstrap')).json()
  const agent = models.find(m => m.externalProtocol === 'ag-ui')
  assert.ok(agent)
  assert.doesNotMatch(JSON.stringify(agent), /\/fixture|HERON_MAF_TEST_SECRET/)
  for (const input of ['begin', 'next']) {
    assert.equal((await call(chat + '/turns', { id: crypto.randomUUID(), text: input })).status, 202)
    await until(s => !s.chat.active, input === 'next')
  }
  assert.equal(requests.length, 2)
  assert.ok(requests.every(r => r.auth === 'Bearer mock' && r.body.forwardedProps.model === 'fixture'))
  assert.equal(requests[1].body.threadId, 'assigned')
  assert.notEqual(requests[1].body.runId, requests[0].body.runId)
  const { rounds } = await until(() => true, true)
  assert.deepEqual(rounds.map(r => r.status), ['completed', 'failed'])
  assert.equal(rounds[0].tokens, 13)
  assert.equal(rounds[0].items.find(i => i.role === 'assistant').text, '杏')
  assert.match(rounds[0].items.find(i => i.role === 'tool').text, /sample/)
  assert.equal(rounds[1].items.find(i => i.role === 'tool').status, 'failed')
  assert.doesNotMatch(JSON.stringify(rounds), /private-input|private-output|Bearer mock/)
})
