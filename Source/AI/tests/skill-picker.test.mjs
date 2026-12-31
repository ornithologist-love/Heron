// Anchor: Docs/architecture/extensions.md#skills-and-tools
import assert from 'node:assert/strict'
import test from 'node:test'
import { installSkillPicker } from '../packages/dsh-web/bridge/skill-picker.js'

test('/skills uses selectable catalog rows and a draft replacement, not a notice or a submission', async () => {
  let command
  const controller = new AbortController()
  const scope = {
    effect: setup => setup(),
    commandUi: { decorate(value) { command = value } },
    sessions: { subagentAddress: id => id === 'child' ? {} : undefined },
  }
  const ctx = { inject: (_names, apply) => apply(scope) }
  const host = { info: { skills: true }, skillContext: id => ({ chat: { id, model: 'api' } }), api(route, body, method, signal) {
    assert.deepEqual([route, body, method, signal], ['skills', undefined, 'GET', controller.signal])
    return [{ name: 'mine', description: 'My skills', personal: true },
      { name: 'shared', description: 'Shared skills', package: 'fruit' }]
  } }
  installSkillPicker(ctx, host)
  const current = { sessionId: 'current' }
  assert.equal(command.name, 'skills')
  assert.equal(command.ui.kind, 'popupSelect')
  assert.equal(command.available(current), true)
  assert.equal(command.available({ sessionId: 'child' }), false)
  const rows = await command.ui.options(current, controller.signal)
  assert.deepEqual(rows.map(row => [row.id, row.group.name]), [['mine', 'personal'], ['shared', 'package:fruit']])
  assert.equal(await command.ui.onSelect(rows[0], current), undefined)
  assert.match(command.ui.replacementText(rows[0]), /mine/)
  host.info.skills = false
  assert.equal(command.available(current), false)
})

test('/skills uses each session’s native command catalog without falling back to API skills', async () => {
  let command
  let model = { externalProtocol: 'codex', agentCommands: true, providerName: 'Codex' }
  let key = 'codex'
  const routes = []
  const scope = { effect: setup => setup(), commandUi: { decorate(value) { command = value } },
    sessions: { subagentAddress: () => undefined } }
  installSkillPicker({ inject: (_names, apply) => apply(scope) }, {
    info: { skills: true }, skillContext: id => ({ chat: { id, model: key }, model }),
    async api(path, _body, _method, signal) {
      signal.throwIfAborted()
      routes.push(path)
      return [{ name: key + '-native', description: key }]
    },
  })
  const session = { sessionId: 'native/session' }
  const signal = new AbortController().signal
  for (const provider of ['codex', 'agy', 'cursor']) {
    key = provider
    model = { externalProtocol: provider === 'codex' ? 'codex' : 'acp', agentCommands: true, providerName: provider }
    assert.equal(command.available(session), true)
    const [option] = await command.ui.options(session, signal)
    assert.equal(command.ui.replacementText(option), '/' + provider + '-native ')
    assert.equal(command.ui.onSelect(option, session), undefined)
    key += '-changed'
    assert.throws(() => command.ui.onSelect(option, session), /执行器已切换/)
  }
  assert.deepEqual(routes, Array(3).fill('chats/native%2Fsession/commands?interactive=true'))
  model = { externalProtocol: 'ag-ui', agentCommands: false }
  assert.equal(command.available(session), false)
})
