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
    sessions: { list: { getSnapshot: () => ({ byId: { item: { title: 'Sample' } } }) } },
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

// Anchor: Docs/architecture/HOST-INTEGRATION.md#h6-多窗口与生命周期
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

async function sidebarModule(entry = "export * from './rows/desktop-sidebar.ts'; export * from './tree.ts'; export * from './session-actions/desktop-confirmations.ts'") {
  const root = path.join(import.meta.dirname, '../packages/dsh-web')
  const result = await build({
    stdin: { contents: entry,
      resolveDir: path.join(root, 'clients/client-ui-workspace/client') },
    alias: Object.fromEntries(Object.entries(paths).map(([name, file]) => [name, path.join(root, file)])),
    bundle: true, format: 'esm', write: false, jsx: 'automatic', loader: { '.module.css': 'text' },
    define: { 'process.env.NODE_ENV': '"production"' },
    plugins: [{ name: 'no-browser-uploads', setup(builder) {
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

// Anchor: Docs/architecture/HOST-INTEGRATION.md#web-调用本机-agent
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

// Anchor: Docs/architecture/dsh-customization.md#仓内组件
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

// Anchor: Docs/architecture/dsh-customization.md#仓内组件
test('workbench session tabs show the runtime mode the session projection publishes', async () => {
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
  const chip = renderToStaticMarkup(createElement(RuntimeModeChip, { mode: 'orchestrated' }))
  assert.match(chip, /data-runtime-mode="orchestrated"/)
  assert.match(chip, /编排模式|Orchestrated mode/)
  assert.equal(renderToStaticMarkup(createElement(RuntimeModeChip, { mode: undefined })), '')
})
