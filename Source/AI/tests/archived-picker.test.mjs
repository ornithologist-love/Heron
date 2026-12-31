// Anchor: Docs/architecture/HOST-INTEGRATION.md#native-session-archive-picker
import test from 'node:test'
import assert from 'node:assert/strict'
import { installArchivedPicker } from '../packages/dsh-web/bridge/archived-picker.js'

function fixture({ localPicker = true, phase = 'plain', accept = true } = {}) {
  let command, receive, binding = { ctx: {} }
  const requests = [], added = ['manual-file'], created = [], released = [], errors = []
  const input = {
    state: { getSnapshot: () => ({ phase }) },
    addAttachments(ids) { if (accept) added.push(...ids); return accept },
    notify(_level, error) { errors.push(error) },
  }
  const scope = {
    commandUi: { register(value) { command = value } },
    sessions: { binding: () => binding },
    conversation: {
      input: { for: () => input },
      createDrafts(id, files) { created.push({ id, files }); return [{ id: 'archive-file' }] },
      releaseDraftAttachments(files) { released.push(...files) },
    },
    effect: run => run(),
  }
  installArchivedPicker({ inject: (_names, apply) => apply(scope) }, {
    info: { localPicker, chats: [{ id: 'original' }, { id: 'other' }] },
  }, {
    postMessage: msg => requests.push(msg),
    addEventListener: (_event, listener) => { receive = listener },
  }, true)
  return { command, requests, added, created, released, errors,
    start: () => command.ui.run({ sessionId: 'original' }),
    replaceBinding: () => { binding = { ctx: {} } },
    reply(data = {}) {
      receive({ data: { event: 'heron-ai-archive-picked', requestId: requests.at(-1).requestId,
        fileName: 'demo.md', markdown: '# demo', ...data } })
    },
  }
}

test('only the matching picker response appends a Markdown draft to the invoking session', async () => {
  const x = fixture()
  x.start()
  x.reply({ requestId: 'unrelated' })
  assert.deepEqual(x.created, [])
  x.reply()
  x.reply()
  assert.deepEqual(x.added, ['manual-file', 'archive-file'])
  assert.equal(x.created[0].id, 'original')
  assert.equal(await x.created[0].files[0].text(), '# demo')
})

test('cancellation and a replaced session binding cannot create attachments', () => {
  const x = fixture()
  x.start()
  x.reply({ fileName: null, markdown: null })
  x.start()
  x.replaceBinding()
  x.reply()
  assert.deepEqual(x.created, [])
  assert.deepEqual(x.added, ['manual-file'])
})

test('draft in flight does not stage files, and a rejected append releases its file', () => {
  const busy = fixture({ phase: 'submitting' })
  busy.start()
  busy.reply()
  assert.equal(busy.created.length, 0)
  const denied = fixture({ accept: false })
  denied.start()
  denied.reply()
  assert.deepEqual(denied.released, [{ id: 'archive-file' }])
  assert.deepEqual(denied.added, ['manual-file'])
})

test('non-local host does not register the native picker command', () => {
  assert.equal(fixture({ localPicker: false }).command, undefined)
})
