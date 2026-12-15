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
  await window.heronAiPresentation.request({ id: 'sample', action: 'new-session' })
  assert.deepEqual(calls, [[]])
  assert.deepEqual(messages.at(-1), { event: 'heron-ai-presentation-result', id: 'sample', ok: true, value: true })
  await window.heronAiPresentation.request({ id: 'open', action: 'select-session', value: 'item' })
  assert.deepEqual(calls, [[], 'item'])
  const toggles = []
  window.addEventListener('heron-toggle-workspace', event => toggles.push(event.detail))
  await window.heronAiPresentation.request({ id: 'group', action: 'toggle-workspace', value: 'project' })
  assert.deepEqual(toggles, ['project'])
  const request = (action, value) => window.heronAiPresentation.request({ id: 'test', action, value })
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
  assert.equal(window.heronAiPresentation, undefined)
})

async function sidebarModule(entry = "export * from './rows/desktop-sidebar.ts'; export * from './tree.ts'; export * from './session-actions/desktop-confirmations.ts'") {
  const root = path.join(import.meta.dirname, '../packages/dsh-web')
  const result = await build({
    stdin: { contents: entry,
      resolveDir: path.join(root, 'clients/client-ui-workspace/client') },
    alias: Object.fromEntries(Object.entries(paths).map(([name, file]) => [name, path.join(root, file)])),
    bundle: true, format: 'esm', write: false,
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
  const { desktopSidebar, sessionDragOrder, moveWorkspace } = await sidebarModule()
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
  const sessions = options => desktopSidebar({ ...input, ...options }).rows.filter(row => row.kind === 'session')
  const members = Array.from({ length: 8 }, (_, i) => 'row' + i)
  const long = limits => desktopSidebar({ ...input, limits, selected: undefined, cards: [],
    list: { projectionsBySession: {}, ids: members, byId: Object.fromEntries(members.map(id => [id, { id, title: id, retainedBy: {} }])) },
    groupExpansion: { sample: true }, orderedWorkspaces: [{ workspaceId: 'sample', sessionIds: members }] })
  const folded = long({})
  assert.equal(folded.accounts.get('sample').length, 5)
  assert.equal(long(Object.fromEntries(folded.overflow)).accounts.get('sample').length, 8)
  const order = sessionDragOrder(members, folded.accounts.get('sample'), { sessionId: 'row0', pinned: false }, { id: 'row1', half: 'after' })
  assert.deepEqual(order, ['row1', 'row0', ...members.slice(2)])
  assert.equal(sessions()[0].detail, 'Example')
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
  const grouped = expanded => desktopSidebar({ ...input, nestWorkspaces: true, orderedWorkspaces: folders,
    groupExpansion: { root: expanded }, canStartSession: id => id === 'leaf' }).rows.filter(row => row.kind === 'workspace')
  assert.deepEqual(grouped(true).map(row => [row.id, row.depth, !!row.createTitle]), [['root', 0, false], ['leaf', 1, true]])
  assert.deepEqual(grouped(false).map(row => row.id), ['root'])
  const history = { query: 'active', status: 'ready', items: [], hasMore: false }
  assert.deepEqual(sessions({ query: 'active', history, limit: 20 }).map(row => row.id), ['active'])
  assert.deepEqual(sessions().map(row => row.id), ['pinned', 'active'])
  assert.deepEqual(sessions().filter(row => row.selected).map(row => row.id), ['active'])
  assert.deepEqual(sessions({ groupExpansion: { sample: false } }).map(row => row.id), ['pinned'])
  assert.deepEqual(sessions({ flat: true, selected: 'pinned' }).filter(row => row.selected).map(row => row.id), ['pinned'])
  assert.deepEqual(sessions({ presentation: { external: { hideLocalWorkspaces: true } } }), [])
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
        id, status: 'completed', items: [{ role: 'user', text: id }, { role: 'assistant', text: 'pear' }],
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
  const atSeq = records.find(r => r.event.type === 'turn/end').event.seq
  assert.equal((await session.fork({ ...address, atSeq })).ok, true)
  assert.equal((await session.fork({ ...address, atSeq: atSeq - 1 })).ok, false)
  await reader.cancel()
  assert.deepEqual(requests, [['chats/fruit/fork', undefined], ['chats/fruit/fork', 1]])
  assert.equal(refreshes, 2)
})
