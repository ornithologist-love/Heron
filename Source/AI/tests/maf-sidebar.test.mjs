// Anchor: Docs/architecture/HOST-INTEGRATION.md
import assert from 'node:assert/strict'
import test from 'node:test'
import path from 'node:path'
import { build } from 'esbuild'
import paths from '../packages/dsh-web/aliases.json' with { type: 'json' }
import { installFacade } from '../packages/dsh-web/bridge/facade.js'

test('native new session delegates once to workspace navigation without preselecting a workspace', async t => {
  const messages = [], calls = []
  globalThis.window = Object.assign(new EventTarget(), {
    chrome: { webview: { postMessage: raw => messages.push(JSON.parse(raw)) } },
  })
  t.after(() => { delete globalThis.window })
  const dispose = installFacade({
    sessions: {
      list: { getSnapshot: () => ({ byId: { item: { title: 'Sample' } } }) },
      subagentAddress: id => ({ parentSessionId: 'item', childSessionId: id, mode: 'one-shot' }),
    },
    contextMenus: { resolve: ({ value }) => ({
      source: { getSnapshot: () => [{ id: 'pin', label: 'Pin' }] },
      select: id => calls.push([value.sessionId, id]), dispose() {},
    }) },
    effect: run => run(),
    uiWorkspace: { startSession: (...args) => calls.push(args), openSession: id => calls.push(id) },
  }, {})
  await window.heronAIPresentation.request({ id: 'sample', action: 'new-session' })
  assert.deepEqual(calls, [[]])
  assert.deepEqual(messages.at(-1), { event: 'heron-ai-presentation-result', id: 'sample', ok: true, value: true })
  await window.heronAIPresentation.request({ id: 'open', action: 'select-session', value: 'item' })
  assert.deepEqual(calls, [[], 'item'])
  const toggles = []
  window.addEventListener('heron-toggle-workspace', event => toggles.push(event.detail))
  await window.heronAIPresentation.request({ id: 'group', action: 'toggle-workspace', value: 'project' })
  assert.deepEqual(toggles, ['project'])
  const request = (action, value) => window.heronAIPresentation.request({ id: 'test', action, value })
  await request('sidebar-menu', { kind: 'session', id: 'item', key: 'one' })
  assert.equal(messages.at(-1).value[0].id, 'pin')
  await request('sidebar-command', { key: 'stale', id: 'pin' })
  await request('sidebar-command', { key: 'one', id: 'pin' })
  assert.deepEqual(calls.slice(2), [['item', 'pin']])
  const child = { parentSessionId: 'item', childSessionId: 'seat' }
  await request('select-subagent', { ...child, parentSessionId: 'other' })
  assert.equal(messages.at(-1).ok, false)
  await request('select-subagent', child)
  assert.deepEqual(calls.slice(3), [{ ...child, mode: 'one-shot' }])
  window.addEventListener('heron-sidebar-rename', event => {
    event.preventDefault()
    event.detail.result = Promise.resolve({ initial: 'Sample' })
  })
  await request('sidebar-rename', { id: 'item', kind: 'session' })
  assert.deepEqual(messages.at(-1).value, { initial: 'Sample' })
  const commands = []
  window.addEventListener('heron-sidebar-command', e => commands.push(e.detail.action))
  for (const action of ['sidebar-view', 'sidebar-add', 'sidebar-create']) await request(action, 'sample')
  assert.deepEqual(commands, ['sidebar-view', 'sidebar-add', 'sidebar-create'])
  dispose()
  assert.equal(window.heronAIPresentation, undefined)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#h6-multi-window-and-lifecycle
test('desktop presentation checks the visible transcript in every split pane', async t => {
  const messages = []
  const transcript = (id, { hidden = false, painted = true, x = 0 } = {}) => ({
    dataset: { conversationSession: id },
    closest: () => hidden ? {} : null,
    checkVisibility: () => painted,
    getBoundingClientRect: () => ({ width: 400, height: 600, left: x, right: x + 400, top: 0, bottom: 600 }),
  })
  globalThis.window = Object.assign(new EventTarget(), { innerWidth: 800, innerHeight: 600,
    chrome: { webview: { postMessage: raw => messages.push(JSON.parse(raw)) } } })
  globalThis.document = { hidden: false, querySelectorAll: () => [
    transcript('left'), transcript('right', { x: 400 }), transcript('parked', { hidden: true }),
    transcript('unpainted', { painted: false }), transcript('offscreen', { x: 800 }),
  ] }
  const dispose = installFacade({ effect: run => run() }, {})
  t.after(() => { dispose(); delete globalThis.window; delete globalThis.document })
  const visible = async sessionId => {
    await window.heronAIPresentation.request({ id: sessionId, action: 'is-session-visible', value: { sessionId } })
    const { ok, value } = messages.at(-1)
    assert.equal(ok, true)
    return value
  }
  assert.equal(await visible('left'), true)
  assert.equal(await visible('right'), true)
  for (const id of ['parked', 'unpainted', 'offscreen', 'elsewhere']) assert.equal(await visible(id), false)
  document.hidden = true
  assert.equal(await visible('left'), false)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('hosted frame keeps workspace bindings without a Web rail or drawer', async t => {
  const { render } = await sidebarModule(`
    import { createElement } from 'react'
    import { renderToStaticMarkup } from 'react-dom/server.browser'
    import { AppFrame } from '../../client-ui-layout/client/AppFrame.tsx'
    export const render = (viewportWidth, sidebarHidden = false) => renderToStaticMarkup(createElement(AppFrame, {
      documentTitle: 'fixture', t: key => key, actions: {},
      useStore: select => select({ layoutInfo: { viewportWidth, sidebar: 280, sidebarHidden } }),
      usePanelInfo: select => select({ activePanelId: null }),
      useFoldedLandscape: () => false, renderSlot: name => name
    }))
  `)
  globalThis.document = { documentElement: { dataset: {}, hasAttribute: () => false } }
  globalThis.location = { hash: '#heron-ai-view=hosted' }
  t.after(() => { delete globalThis.document; delete globalThis.location })
  for (const width of [420, 1300]) {
    const html = render(width)
    assert.match(html, /grid-template-columns:0px /)
    assert.match(html, /hidden="">sidebar<\/div>/)
    assert.doesNotMatch(html, /data-sidebar-mask|data-shell-leading/)
    assert.match(html, />main<\/div>/)
  }
  globalThis.location.hash = ''
  assert.match(render(1300), /grid-template-columns:280px /)
  assert.doesNotMatch(render(1300, true), />sidebar<\/div>/)
})

async function sidebarModule(entry = "export * from './rows/desktop-sidebar.ts'; export * from './tree.ts'; export * from './session-actions/desktop-confirmations.ts'", platform = 'browser') {
  const root = path.join(import.meta.dirname, '../packages/dsh-web')
  const result = await build({
    stdin: { contents: entry,
      resolveDir: path.join(root, 'clients/client-ui-workspace/client') },
    alias: Object.fromEntries(Object.entries(paths).map(([name, file]) => [name, path.join(root, file)])),
    bundle: true, platform, format: 'esm', write: false, jsx: 'automatic', loader: { '.module.css': 'text' },
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{ name: 'no-browser-uploads', setup(builder) {
      // Load the actual dropdown without pulling in the unrelated Markdown browser runtime.
      builder.onLoad({ filter: /ui-primitives[\\/]index\.ts$/ }, () => ({ contents:
        "export { Menu } from './Menu.tsx'; export { IconChevronDownOutlineRegular } from './icons/index.tsx'" }))
      builder.onLoad({ filter: /bridge[\\\\/]api\.js$/ }, () => ({ contents: 'export const attachment = null' }))
    } }],
  })
  return import('data:text/javascript;base64,' + Buffer.from(result.outputFiles[0].contents).toString('base64'))
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('native confirmations are single use, cancellable and checked against live access', async t => {
  const { registerDesktopConfirmations } = await sidebarModule()
  globalThis.window = new EventTarget()
  t.after(() => { delete globalThis.window })
  const committed = []
  let allowed = true
  const dispose = registerDesktopConfirmations(
    { remoteAccess: { source: () => ({ getSnapshot: () => allowed }) } },
    { list: { getSnapshot: () => ({ byId: { sample: {} } }) } },
    { list: { getSnapshot: () => ({ items: [{ workspaceId: 'sample' }], archivedSessionIds: [] }) },
      delete: id => committed.push(['delete', id]) },
    key => key, async () => ({ displayTitle: 'Sample', activity: [] }),
    () => assert.fail(), id => committed.push(['stop', id]), () => '')
  const run = (operation, key, accepted) => {
    const detail = { operation, key, id: 'sample', archived: false, accepted }
    window.dispatchEvent(new CustomEvent('heron-sidebar-confirm', { cancelable: true, detail }))
    return detail.result
  }
  await run('delete', 'cancel')
  await run('settle', 'cancel', false)
  await run('settle', 'cancel', true)
  await run('archive', 'denied')
  allowed = false
  await run('settle', 'denied', true)
  allowed = true
  await run('archive', 'accept')
  assert.deepEqual(committed, [])
  await run('settle', 'accept', true)
  await run('settle', 'accept', true)
  assert.deepEqual(committed, [['stop', 'sample']])
  dispose()
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('desktop workspace projection follows Web selection, visibility and pin order', async () => {
  const { desktopCatalog, sessionDragOrder, moveWorkspace } = await sidebarModule()
  const ids = ['old', 'active', 'child', 'draft', 'pinned']
  const byId = Object.fromEntries(ids.map(id => [id, { id, title: id, retainedBy: {} }]))
  byId.child.origin = 'subagent'
  byId.draft.blank = true
  byId.active.retainedBy.mainView = 1
  const input = {
    canStartSession: () => true, list: { ids, byId, projectionsBySession: {} }, orderedWorkspaces: [{ workspaceId: 'sample', title: 'Sample', sessionIds: ids }],
    orderedFlatSessionIds: ids, orderedUngroupedSessionIds: [], sessionStatuses: new Map(),
    rowState: { archivedSessionIds: ['old'], pinnedSessionIds: ['pinned'], archivedFilter: 'default' },
    presentation: { layout: 'cards', items: [] }, cards: [{ id: 'pinned', title: 'Pinned', status: { running: false }, workspaceTitle: 'Example' }],
    groupExpansion: {}, selected: 'active', t: key => key, title: row => row.title, time: () => '',
  }
  const { catalog, accounts } = desktopCatalog(input)
  assert.deepEqual(catalog.cards.map(c => c.workspace), ['Example'])
  assert.deepEqual(catalog.sessions.map(s => s.row.id), ['pinned', 'active'])
  assert.equal(catalog.sessions.find(s => s.row.selected).row.id, 'active')
  assert.deepEqual(accounts.get('sample').map(s => s.id), ['active'])
  byId.child.parentId = 'active'
  const agents = [{ id: 'child', mode: 'one-shot', label: 'Worker', running: true }]
  input.list.projectionsBySession.active = { values: { subagentCatalog: agents } }
  const selected = desktopCatalog({ ...input, selected: 'child' }).catalog
  assert.equal(selected.selectedAgent, 'child')
  assert.deepEqual(selected.sessions.find(s => s.row.selected).agents, agents)
  assert.deepEqual(selected.sessions.map(s => s.row.id), ['pinned', 'active'])
  assert.equal(desktopCatalog({ ...input, groupExpansion: { sample: false } }).catalog.folders[0].expanded, false)
  assert.equal(desktopCatalog({ ...input, flat: true }).catalog.cards.length, 0)
  const order = sessionDragOrder(ids, catalog.sessions.map(s => s.row), { sessionId: 'active', pinned: false }, { id: 'pinned', half: 'after' })
  assert.equal(order, undefined)
  const folders = [
    { workspaceId: 'root', path: '/example', sessionIds: [] },
    { workspaceId: 'leaf', path: '/example/sub', sessionIds: ids },
  ]
  const moves = []
  const insert = async (...args) => { moves.push(args) }
  moveWorkspace(folders, new Map([['leaf', 'root']]), 'leaf', { id: 'root', half: 'before' }, insert)
  assert.deepEqual(moves, [])
  moveWorkspace(folders, new Map(), 'leaf', { id: 'root', half: 'before' }, insert)
  assert.deepEqual(moves, [['leaf', 'root']])
  const nested = desktopCatalog({ ...input, nestWorkspaces: true, orderedWorkspaces: folders,
    groupExpansion: { root: false }, canStartSession: id => id === 'leaf' }).catalog
  assert.equal(nested.parents.leaf, 'root')
  assert.equal(nested.folders.find(g => g.row.id === 'leaf').row.createTitle, 'actions.newSession')
  assert.equal(desktopCatalog({ ...input, presentation: { external: { hideLocalWorkspaces: true }, items: [] } }).catalog.hidden, true)
})

// Anchor: Docs/architecture/ARCHITECTURE.md#native-model-turn
test('commentary does not render initial indentation as code in previews or history', async () => {
  const { installSessions, parseGfm, parseGfmWithMath } = await sidebarModule(`
    export { installSessions } from '../../../bridge/session.js'
    export { parseGfm, parseGfmWithMath } from '../../../shell-src/ui-primitives/markdown/parse.ts'
  `, 'node')
  const chat = { id: 'example', model: 'sample' }
  const item = { role: 'assistant', status: 'streaming', text: '\r\n    ' }
  const round = { id: 'one', status: 'running', items: [{ role: 'user', text: 'example' }, item] }
  let send
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {},
    follow(_, accept) { send = () => accept({ chat, from: 0, rounds: [round] }); send(); return () => {} },
  }
  installSessions({ provide() {} }, host)
  const follow = () => host.remote.session.follow({ address: { sessionId: chat.id } }, AbortSignal.timeout(3000)).getReader()
  const reader = follow()
  await reader.read()
  item.phase = 'commentary'
  item.text += '正 在 检查'
  send()
  assert.equal((await reader.read()).value.frame.type, 'start')
  const { frame } = (await reader.read()).value
  assert.equal(frame.chunk.text, '\r\n正 在 检查')
  assert.equal(parseGfm(frame.chunk.text).children[0].type, 'paragraph')
  item.text += '  继续'
  send()
  assert.equal((await reader.read()).value.frame.chunk.text, '  继续')
  await reader.cancel()

  item.status = 'completed'
  item.text += '\n\n```text\n    keep indentation\n```'
  const indented = '    preserve answer indentation'
  round.status = 'completed'
  round.items.push({ role: 'reasoning', text: indented }, { role: 'assistant', phase: 'final_answer', text: indented })
  const replay = follow()
  const { records } = (await replay.read()).value
  await replay.cancel()
  const [progress, reasoning, answer] = records.filter(r => r.event.type === 'assistant/message')
    .map(r => r.event.data.message.content[0].text)
  const [paragraph, fence] = parseGfmWithMath(progress).children
  assert.equal(paragraph.type, 'paragraph')
  assert.equal(paragraph.children[0].value, '正 在 检查  继续')
  assert.equal(fence.type, 'code')
  assert.equal(fence.value, '    keep indentation')
  assert.equal(item.text.startsWith('\r\n    '), true)
  assert.equal(reasoning, indented)
  assert.equal(answer, indented)

  // Chat completion streams can omit phase even after the tool arrives.
  delete item.phase
  item.text = ' '.repeat(14) + 'Checking files.\n\n    sample()'
  round.items.splice(2, 0, { role: 'tool', id: 'lookup', text: 'lookup', status: 'completed' })
  delete round.items.at(-1).phase
  const unlabelled = follow()
  const snapshot = (await unlabelled.read()).value
  await unlabelled.cancel()
  const texts = snapshot.records.filter(r => r.event.type === 'assistant/message')
    .map(r => r.event.data.message.content[0].text)
  assert.deepEqual(texts, ['Checking files.\n\n    sample()', indented, indented])
  assert.deepEqual(parseGfmWithMath(texts[0]).children.map(n => n.type), ['paragraph', 'code'])

  round.status = 'running'
  round.items.splice(2)
  item.status = 'streaming'
  item.text = '    sample()'
  const late = follow()
  await late.read()
  assert.equal((await late.read()).value.frame.type, 'start')
  assert.equal((await late.read()).value.frame.chunk.text, item.text)
  item.phase = 'commentary'
  item.text += ' finished'
  send()
  assert.equal((await late.read()).value.frame.outcome.kind, 'superseded')
  assert.equal((await late.read()).value.frame.type, 'start')
  assert.equal((await late.read()).value.frame.chunk.text, 'sample() finished')
  await late.cancel()
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('a manual checkpoint arriving after turn end renders once without replaying the turn', async () => {
  const { installSessions, compactionDefinition } = await sidebarModule(
    "export * from '../../../bridge/session.js'; export * from '../../client-ui-chat/client/conversation-nodes/compaction.ts'")
  const chat = { id: 'fruit', model: 'sample' }
  const round = { id: 'one', status: 'completed', items: [{ role: 'user', text: 'fruit' }] }
  let send
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {},
    follow(_, accept) { send = () => accept({ chat, from: 0, rounds: [round] }); send(); return () => {} },
  }
  installSessions({ provide() {} }, host)
  const reader = host.remote.session.follow({ address: { sessionId: chat.id } }, new AbortController().signal).getReader()
  await reader.read()
  round.items.push({ role: 'compaction', id: 'one', status: 'manual', text: 'pear' })
  send()
  send()
  round.items.push({ role: 'compaction', id: 'two', status: 'manual', text: 'apple' })
  send()
  const matches = []
  for (const type of ['compaction/start', 'compaction/summary', 'compaction/end']) {
    const { event } = (await reader.read()).value
    assert.equal(event.type, type)
    assert.equal(compactionDefinition.match(event).id, 'one')
    matches.push({ event })
  }
  assert.equal(compactionDefinition.buildViewNode({ matches }).data.summary, 'pear')
  assert.equal((await reader.read()).value.event.data.compactionId, 'two')
  await reader.cancel()

  // A continuation starts with a checkpoint alone. No preceding turn sets its clock.
  host.follow = (_, accept) => {
    accept({ chat: { ...chat, updated: 1234 }, seed: [round.items[1]], from: 0, rounds: [] })
    return () => {}
  }
  const fresh = host.remote.session.follow({ address: { sessionId: chat.id } }, new AbortController().signal).getReader()
  const { records } = (await fresh.read()).value
  assert.deepEqual(records.map(({ event }) => [event.type, event.time]), [
    ['compaction/start', 1234], ['compaction/summary', 1234], ['compaction/end', 1234],
  ])
  await fresh.cancel()
})

// Anchor: Docs/architecture/ARCHITECTURE.md
test('live and replayed manual compaction settle the same native command node', async () => {
  const { installSessions, commandDefinition, compactionDefinition } = await sidebarModule(`
    export { installSessions } from '../../../bridge/session.js'
    export { commandDefinition } from '../../client-ui-chat/client/conversation-nodes/command.ts'
    export { compactionDefinition } from '../../client-ui-chat/client/conversation-nodes/compaction.ts'
  `)
  const chat = { id: 'orchard', updated: 100, model: 'sample' }
  const round = { id: 'first', started: 100, ended: 200, status: 'completed', items: [{ role: 'user', text: 'fruit' }] }
  let follow
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {},
    follow(_, accept) { follow = accept; follow({ chat, from: 0, rounds: [round] }); return () => {} },
  }
  installSessions({ provide() {} }, host)
  const open = () => host.remote.session.follow({ address: { sessionId: chat.id } }, new AbortController().signal).getReader()
  const live = open()
  await live.read()
  const accepts = operation => follow({ chat, from: 0, rounds: [round], manualCompaction: operation })
  const matches = []
  let state
  async function readCommand(commandId, count) {
    for (let i = 0; i < count; i++) {
      const { event } = (await live.read()).value
      const match = commandDefinition.match(event)
      assert.equal(match?.id, commandId)
      assert.equal(compactionDefinition.match(event), null)
      const entry = { event }
      matches.push(entry)
      state = match.role === 'start' ? commandDefinition.start({}, entry) : commandDefinition.update({ state }, entry)
    }
    return commandDefinition.buildViewNode({ state, matches, id: commandId })
  }
  accepts({ commandId: 'failed', started: 300 })
  assert.equal((await readCommand('failed', 2)).data.command.outcome, null)
  accepts(null)
  const rejected = await readCommand('failed', 2)
  assert.equal(rejected.data.command.outcome.kind, 'error')
  assert.equal(rejected.data.compaction, null)
  accepts({ commandId: 'compact', started: 400 })
  const pending = await readCommand('compact', 2)
  assert.equal(pending.kind, 'manual-compaction')
  assert.equal(pending.data.command.outcome, null)
  round.items.push({ role: 'compaction', id: 'checkpoint', sourceCommandId: 'compact',
    status: 'manual', started: 400, ended: 500, text: 'saved summary' })
  accepts(null)
  accepts(null)
  const completed = await readCommand('compact', 3)
  assert.equal(completed.data.command.commandId, pending.data.command.commandId)
  assert.equal(completed.data.command.outcome.kind, 'success')
  assert.equal(completed.data.compaction.summary, 'saved summary')
  accepts({ commandId: 'another', started: 600 })
  await readCommand('another', 2) // No duplicate settlement from the repeated snapshot.
  await live.cancel()

  const replay = open()
  const { records } = (await replay.read()).value
  await replay.cancel()
  const replayMatches = records.filter(({ event }) => commandDefinition.match(event)?.id === 'compact')
  const restored = commandDefinition.buildViewNode({ matches: replayMatches, id: 'compact' })
  assert.equal(restored.data.compaction.summary, completed.data.compaction.summary)
  assert.equal(restored.data.command.outcome.kind, 'success')
  assert.ok(records.every(({ event }) => compactionDefinition.match(event) === null))
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#external-agent-questions
test('external questions survive replays and answer only their original live challenge', async t => {
  const { installSessions, createWaterfallRequest } = await sidebarModule(`
    export { installSessions } from '../../../bridge/session.js'
    export { createWaterfallRequest } from '../../client-ui-user-questions/client/contract/slots.ts'
  `)
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const flush = () => new Promise(resolve => setImmediate(resolve))
  const chat = { id: 'orchard', updated: 100 }
  const questions = [{ id: 'fruit', question: 'Pick fruit', multiSelect: true, options: [{ label: 'Pear' }, { label: 'Plum' }] }]
  const cards = [], posts = []
  let send, ready = false
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {},
    follow(_, accept) { send = accept; return () => {} },
    emitScoped(id, event, request, next) {
      if (!ready) return next()
      const card = createWaterfallRequest(undefined, request.signal, () => {})
      cards.push({ id, event, ...request, ...card.channel })
      return card.result
    },
    api(path, data) {
      if (posts.push([path, data]) === 1) throw Error('connection lost')
    },
  }
  installSessions({ provide() {} }, host)
  const reader = host.remote.session.follow({ address: { sessionId: chat.id } }, new AbortController().signal).getReader()
  t.after(() => reader.cancel())
  const update = id => send({ chat, from: 0, rounds: [], question: { id, turn: 'harvest', questions } })
  update('early')
  await flush()
  ready = true
  t.mock.timers.runAll()
  update('early')
  assert.equal(cards.length, 1)
  assert.deepEqual([cards[0].id, cards[0].event, cards[0].questions], [chat.id, 'user-questions/request', questions])
  const answers = [{ id: 'fruit', selected: ['Pear', 'Plum'], custom: 'Apple' }]
  cards[0].resolve({ answers })
  await flush()
  t.mock.timers.runAll()
  assert.equal(posts.length, 1)
  cards[1].resolve({ answers })
  await flush()
  update('late')
  cards[2].reject('ASK_CANCELLED')
  await flush()
  update('detached')
  await reader.cancel()
  assert.equal(cards[3].signal.aborted, true)
  const path = 'chats/orchard/turns/harvest/answer'
  const first = [path, { challenge: 'early', answers }]
  assert.deepEqual(posts, [first, first, [path, { challenge: 'late', answers: null }]])
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-calling-local-agent
test('native web activity replays with API search semantics and its own clock', async () => {
  const { installSessions, toolDefinition, webCardModel } = await sidebarModule(`
    export { installSessions } from '../../../bridge/session.js'
    export { toolDefinition } from '../../client-ui-chat/client/conversation-nodes/tool.ts'
    export { webCardModel } from '../../client-ui-tool/client/tool/models/web-card-model.ts'
  `)
  const chat = { id: 'orchard', model: 'sample' }
  const detail = JSON.stringify({ sources: [{ url: 'https://example.org/pear', title: 'Pear' }], truncated: false })
  const round = { id: 'one', started: 100, ended: 5000, status: 'completed', items: [
    { role: 'tool', id: 'acp-a', text: 'ACP · search · "pear" on Web', status: 'completed' },
    { role: 'tool', id: 'codex/main/b', text: 'Codex · web_search · pear', started: 1200, ended: 1500, status: 'completed', detail },
    { role: 'tool', id: 'acp-c', text: 'ACP · search · pear', status: 'completed' },
  ] }
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {},
    follow(_, send) { send({ chat, from: 0, rounds: [round] }); return () => {} },
  }
  installSessions({ provide() {} }, host)
  const reader = host.remote.session.follow({ address: { sessionId: chat.id } }, new AbortController().signal).getReader()
  const { records } = (await reader.read()).value
  await reader.cancel()
  const [legacy, web, file] = records.filter(r => r.event.type === 'agent/activity')
    .map(({ event }) => toolDefinition.start(toolDefinition.match(event), { event }).root)
  assert.equal(legacy.name, 'web_search')
  assert.equal(legacy.call.argsRaw, '{"query":"pear"}')
  assert.deepEqual(legacy.content, [])
  assert.equal(file.name, 'grep')
  assert.deepEqual([web.callTime, web.time], [1200, 1500])
  assert.equal(webCardModel(web).sources[0].title, 'Pear')
})

test('sidebar forks the latest prefix and chat forks only at a recorded turn end', async () => {
  const { installSessions } = await sidebarModule("export * from '../../../bridge/session.js'")
  const chat = { id: 'fruit', model: 'sample' }
  const requests = []
  let refreshes = 0
  const host = {
    info: { models: [], chats: [chat] }, remote: {}, subscribe() {}, emit() {},
    modelSelection() {}, permissionSelection() {}, refresh() { refreshes++ },
    api(route, body) { requests.push([route, body.turns]); return { id: 'branch' } },
    follow(_, send) {
      send({ chat, from: 0, rounds: ['one', 'two'].map(id => ({
        id, status: 'completed', items: [{ role: 'user', text: id },
          { role: 'tool', id: 'lookup', text: 'tool_search', status: 'completed',
            toolInput: '{"query":"fruit"}', toolOutput: 'apple' },
          { role: 'assistant', text: 'pear' }],
      })) })
      return () => {}
    },
  }
  installSessions({ provide() {} }, host)
  const session = host.remote.session
  const address = { sessionId: chat.id }
  assert.equal((await session.fork(address)).value.sessionId, 'branch')
  const reader = session.follow({ address }, new AbortController().signal).getReader()
  const { records } = (await reader.read()).value
  assert.equal(records.find(r => r.event.type === 'tool/call').event.data.arguments, '{"query":"fruit"}')
  assert.equal(records.find(r => r.event.type === 'tool/result').event.data.message.content[0].text, 'apple')
  const atSeq = records.find(r => r.event.type === 'turn/end').event.seq
  assert.equal((await session.fork({ ...address, atSeq })).ok, true)
  assert.equal((await session.fork({ ...address, atSeq: atSeq - 1 })).ok, false)
  await reader.cancel()
  assert.deepEqual(requests, [['chats/fruit/fork', undefined], ['chats/fruit/fork', 1]])
  assert.equal(refreshes, 2)
})

// Anchor: Docs/architecture/dsh-customization.md#in-repo-components
test('workbench rename uses the tab Session and checks access again before opening the dialog', async () => {
  const { createSessionTabRename, SESSION_TAB_TYPE, createSnapshotStore } = await sidebarModule(`
    export { createSessionTabRename, SESSION_TAB_TYPE } from '../../docking/client/session-tab-rename.ts'
    export { createSnapshotStore } from '@deepseek-ai/dsh-client-store'
  `)
  const tab = { id: 'target', type: SESSION_TAB_TYPE, title: 'Cached title' }
  const summary = { id: tab.id, title: 'Current title', blank: false }
  const other = { id: 'other', title: 'Other session', blank: false }
  const sessions = createSnapshotStore({ byId: { [other.id]: other, [tab.id]: summary } })
  const allowed = new Set([tab.id, other.id])
  const requests = []
  const workbench = createSessionTabRename(sessions, id => allowed.has(id), (...args) => requests.push(args))
  assert.equal(workbench.canRenameTab(tab), true)
  allowed.delete(tab.id)
  workbench.renameTab(tab)
  assert.deepEqual(requests, [])
  allowed.add(tab.id)
  workbench.renameTab({ ...tab, type: 'file' })
  workbench.renameTab(tab)
  assert.deepEqual(requests, [[tab.id, summary.title]])
})

// Anchor: Docs/architecture/dsh-customization.md#in-repo-components
test('workbench session tabs show the runtime mode the session projection publishes', async t => {
  const { sessionRuntimeMode, runtimeModeOf, RuntimeModeChip, createElement, renderToStaticMarkup } = await sidebarModule(`
    export { sessionRuntimeMode, runtimeModeOf } from '../../docking/client/runtime-mode.ts'
    export { RuntimeModeChip } from '../../docking/client/runtime-mode-chip.tsx'
    export { createElement } from 'react'
    export { renderToStaticMarkup } from 'react-dom/server.browser'
  `)
  // Only the two runtime modes are labelled; any other preset publishes nothing here.
  assert.equal(runtimeModeOf('solo'), 'solo')
  assert.equal(runtimeModeOf('orchestrated'), 'orchestrated')
  assert.equal(runtimeModeOf('standard'), undefined)
  assert.equal(runtimeModeOf(undefined), undefined)
  const listed = { byId: { one: { projectionValues: { agentPreset: 'orchestrated' } } } }
  const stored = { byId: { one: {} }, projectionsBySession: { one: { values: { agentPreset: 'solo' } } } }
  assert.equal(sessionRuntimeMode(listed, 'one'), 'orchestrated')
  assert.equal(sessionRuntimeMode(stored, 'one'), 'solo')
  assert.equal(sessionRuntimeMode({ byId: {} }, 'one'), undefined)
  assert.equal(sessionRuntimeMode(listed, undefined), undefined)
  assert.equal(sessionRuntimeMode(undefined, 'one'), undefined)
  globalThis.document = { activeElement: null }
  t.after(() => { delete globalThis.document })
  const chip = renderToStaticMarkup(createElement(RuntimeModeChip, { mode: 'orchestrated' }))
  assert.match(chip, /data-runtime-mode="orchestrated"/)
  assert.match(chip, /编排模式|Orchestrated mode/)
  assert.match(chip, /aria-haspopup="menu"/)
  const switching = renderToStaticMarkup(createElement(RuntimeModeChip, { mode: 'solo', runningMode: 'orchestrated' }))
  assert.doesNotMatch(switching, /disabled/)
  assert.match(switching, /下轮生效|Next turn/)
  assert.equal(renderToStaticMarkup(createElement(RuntimeModeChip, { mode: undefined })), '')
})

// Anchor: Docs/architecture/dsh-customization.md#in-repo-components
test('terminal builtin registers as a multi-instance content tab for center left/right docking', async t => {
  globalThis.window = Object.assign(new EventTarget(), {
    innerWidth: 1400, innerHeight: 900,
    setTimeout: globalThis.setTimeout, clearTimeout: globalThis.clearTimeout,
  })
  t.after(() => { delete globalThis.window })

  const root = path.join(import.meta.dirname, '../packages/dsh-web')
  const built = await build({
    stdin: {
      contents: `
        export { builtinTabs } from './builtins/tabs.tsx'
        export { tabSurface, createBetterSidebarService } from './service.ts'
        export { createSidebarStore, allLeaves } from './state.ts'
      `,
      resolveDir: path.join(root, 'clients/docking/client'),
    },
    alias: Object.fromEntries(Object.entries(paths).map(([name, file]) => [name, path.join(root, file)])),
    bundle: true, format: 'esm', write: false, jsx: 'automatic', loader: { '.module.css': 'text' },
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{
      name: 'stub-tab-views',
      setup(builder) {
        builder.onLoad({ filter: /ui-primitives[\\/]index\.ts$/ }, () => ({
          contents: 'export const IconCodeOutlineRegular = () => null, IconPanelLeftOutlineRegular = () => null, FileTypeIcon = () => null',
        }))
        builder.onLoad({ filter: /builtins[\\/]tab-icons\.tsx$/ }, () => ({
          contents: 'export const changesTabIcon = null, filesTabIcon = null, sidechatTabIcon = null, tasksTabIcon = null, terminalTabIcon = null',
        }))
        builder.onLoad({ filter: /(EditorHost|open-with-settings|CommitModelSettings|ChangesTab|DiffTab|SubagentView|NativeSidechatTab|terminal-lazy|TerminalShellChip|sidebar-file|api)\.(tsx|ts)$/ }, () => ({
          contents: 'export const EditorHost = () => null, OpenWithSettings = () => null, CommitModelSettings = () => null, ChangesTab = () => null, opCountOf = () => 0, DiffTab = () => null, SubagentView = () => null, NativeSidechatTab = () => null, sidechatThreadIdOf = () => undefined, LazyTerminalBottom = () => null, TerminalShellChip = () => null, openSidebarFile = () => {}, api = { sidechatDispose: async () => {} }',
        }))
      },
    }],
  })
  const { builtinTabs, tabSurface, createSidebarStore, createBetterSidebarService, allLeaves } =
    await import('data:text/javascript;base64,' + Buffer.from(built.outputFiles[0].contents).toString('base64'))

  const requests = []
  let service
  const ctx = {
    get: name => {
      if (name === 'betterSidebar') return service
      if (name === 'terminalAccess') return { blocked: () => undefined, request: (sid, cid) => requests.push([sid, cid]) }
      if (name === 'webTerminals') return { view() {}, close() {}, recover: async () => [] }
      return undefined
    },
  }
  const store = createSidebarStore({ load: () => null, save: () => {} })
  store.setSession('session-1', 'C:/repo')
  t.after(() => store.dispose?.())
  service = createBetterSidebarService(store, ctx)
  const terminal = builtinTabs(ctx).find(tab => tab.id === 'terminal-bottom')
  assert.ok(terminal)
  assert.equal(terminal.bottomOnly, undefined)
  assert.equal(terminal.multiple, true)
  assert.equal(tabSurface(terminal, { id: 'terminal-bottom', type: 'terminal-bottom', title: 'Terminal' }), 'content')
  service.registerTab(terminal)

  // Seed a conversation tab in the center canvas so opening a terminal auto-splits beside it.
  store.reduce(s => ({
    ...s,
    panels: {
      ...s.panels,
      center: {
        side: 'center',
        size: 0,
        open: true,
        tree: { kind: 'leaf', id: 'pane-center', tabs: [{ id: 'session-1', type: 'workspace-conversation', title: 'Chat' }], active: 'session-1' },
      },
    },
    activePane: 'pane-center',
  }))

  service.openTab({ type: 'terminal-bottom' }, { sessionId: 'session-1', cwd: 'C:/repo' })
  service.openTab({ type: 'terminal-bottom' }, { sessionId: 'session-1', cwd: 'C:/repo' })

  const state = store.getSnapshot().state
  const centerLeaves = allLeaves(state.panels.center.tree)
  assert.equal(centerLeaves.length, 2)
  assert.deepEqual(centerLeaves[0].tabs.map(t => t.type), ['workspace-conversation'])
  const opened = centerLeaves[1].tabs
  assert.equal(opened.length, 2)
  assert.notEqual(opened[0].id, opened[1].id)
  assert.notEqual(opened[0].meta.terminalInstance, opened[1].meta.terminalInstance)
  assert.equal(opened[1].title, `${opened[0].title} 2`)
  assert.equal(requests.length, 2)
  assert.equal(allLeaves(state.panels.right.tree).flatMap(l => l.tabs).length, 0)
})
