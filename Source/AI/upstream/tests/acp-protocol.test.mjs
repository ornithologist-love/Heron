// Anchor: Docs/architecture/extensions.md#本机-agent
import assert from 'node:assert/strict'
import test from 'node:test'
import { StreamHandoff } from '../acp/src/host/composition/stream-handoff.ts'
import { streamProtocolTurn } from '../acp/src/host/composition/protocol-stream.ts'
import { registerAgentProfile } from '../acp/src/host/composition/agent-registration.ts'
import { isNativePermissionWrite, sessionOptionDeclarations, sessionOptionWrite } from '../acp/src/host/composition/protocol-options.ts'

test('ACP publishes an Agent catalog and protocol; catalog refresh never withdraws the protocol', () => {
  const calls = [], profile = { protocol: 'fixture-protocol', sessionOptions: async () => [], writeSessionOption: async () => {} }
  const handle = registerAgentProfile({
    llm: { registerAgentCatalog: () => Object.assign(() => calls.push('catalog-close'), { refresh: () => calls.push('catalog-refresh') }),
      registerAdapter: () => assert.fail('single-inference adapter registered') },
    agents: { registerProtocol: (_route, driver) => { assert.equal(driver, profile); calls.push('protocol-open'); return () => calls.push('protocol-close') } },
    agentSessionOptions: { register: () => () => calls.push('options-close') }, emit() {},
  }, 'isolated-provider', profile)
  handle.refresh()
  assert.deepEqual(calls, ['protocol-open', 'catalog-refresh'])
  handle(); handle()
  assert.equal(calls.filter(value => value === 'protocol-close').length, 1)
})

test('ACP steering remains within one protocol stream and exposes only the actual terminal finish', async () => {
  const remote = new StreamHandoff(), ready = Promise.withResolvers(), calls = []
  remote.attach((async function* () {
    yield { type: 'text-delta', index: 0, text: 'fixture initial' }
    await ready.promise
    yield { type: 'text-delta', index: 1, text: 'fixture after steering' }
    yield { type: 'finish', reason: { kind: 'stop' } }
  })())
  const messages = [{ id: 'isolated-input', role: 'user', source: { kind: 'user' }, content: [{ type: 'text', text: 'fixture steering' }] }]
  const turn = { admitSteering: async () => { calls.push('admit'); return messages } }, cursor = { nextIndex: 0 }
  const resume = accepted => {
    assert.equal(accepted, messages); calls.push('dispatch'); ready.resolve()
    return streamProtocolTurn(remote, turn, resume, cursor)
  }
  const output = streamProtocolTurn(remote, turn, resume, cursor)
  const first = (await output.next()).value
  remote.request()
  const rest = await Array.fromAsync(output)
  assert.equal(first.text, 'fixture initial')
  assert.deepEqual(calls, ['admit', 'dispatch'])
  assert.equal(rest.filter(chunk => chunk.type === 'finish').length, 1)
  assert.equal(rest.find(chunk => chunk.type === 'text-delta').index, 1)
  assert.equal(cursor.nextIndex, 2)
})

test('rejected steering leaves the original ACP execution running without dispatching replacement input', async () => {
  const remote = new StreamHandoff(), ready = Promise.withResolvers()
  remote.attach((async function* () {
    yield { type: 'text-delta', index: 0, text: 'fixture' }
    await ready.promise
    yield { type: 'finish', reason: { kind: 'stop' } }
  })())
  const output = streamProtocolTurn(remote, { admitSteering: async () => { ready.resolve(); return [] } },
    () => assert.fail('rejected input dispatched'), { nextIndex: 0 })
  await output.next(); remote.request()
  assert.equal((await Array.fromAsync(output)).filter(chunk => chunk.type === 'finish').length, 1)
})

test('ACP mode and config controls use shared enum/toggle declarations while models stay in the picker', () => {
  const options = sessionOptionDeclarations({ currentModeId: 'fixture-mode', modes: [{ id: 'fixture-mode', name: 'Fixture' }], configOptions: [
    { type: 'select', id: 'opaque-model', category: 'model', name: 'Model', currentValue: 'fixture', options: [{ value: 'fixture', name: 'Fixture' }] },
    { type: 'select', id: 'thought_level', name: 'Reasoning', currentValue: 'fixture', options: [{ value: 'fixture', name: 'Fixture' }] },
    { type: 'boolean', id: 'fixture-toggle', name: 'Fixture toggle', currentValue: false },
    { type: 'select', id: 'fixture-mode', category: 'mode', name: 'Mode', currentValue: 'safe', options: [{ group: 'fixture', name: 'Fixture', options: [{ value: 'safe', name: 'Safe' }] }] },
  ] })
  assert.deepEqual(options.map(option => option.id), ['config/fixture-toggle', 'config/fixture-mode'])
  assert.deepEqual(sessionOptionWrite(options[0].id, true), { kind: 'config', id: 'fixture-toggle', value: true })
  assert.deepEqual(sessionOptionWrite('mode', 'fixture-mode'), { kind: 'mode', id: 'fixture-mode' })
})

test('host-owned permissions hide only duplicate permission controls and identify saved overrides', () => {
  const source = { currentModeId: 'fixture-default', modes: [{ id: 'fixture-default', name: 'Fixture' }], configOptions: [
    { type: 'select', id: 'opaque-mode', category: 'mode', name: 'Mode', currentValue: 'fixture-default', options: [] },
    { type: 'boolean', id: 'fixture-toggle', name: 'Fixture toggle', currentValue: false },
  ] }
  assert.deepEqual(sessionOptionDeclarations(source, true).map(option => option.id), ['config/fixture-toggle'])
  assert.equal(isNativePermissionWrite(sessionOptionWrite('config/opaque-mode', 'fixture-default'), source.configOptions), true)
  assert.equal(isNativePermissionWrite(sessionOptionWrite('mode', 'fixture-default'), source.configOptions), true)
  assert.equal(isNativePermissionWrite(sessionOptionWrite('config/fixture-toggle', true), source.configOptions), false)
})


test('failed native admission cancels and drains a suspended ACP execution', async () => {
  const remote = new StreamHandoff(), closed = Promise.withResolvers()
  let cancellations = 0
  remote.cancel = () => { cancellations++; closed.resolve() }
  remote.attach((async function* () {
    yield { type: 'text-delta', index: 0, text: 'fixture' }
    await closed.promise
    yield { type: 'finish', reason: { kind: 'aborted' } }
  })())
  const failure = Error('isolated admission failed')
  const output = streamProtocolTurn(remote, { admitSteering: async () => { throw failure } },
    () => assert.fail('input dispatched'), { nextIndex: 0 })
  await output.next(); remote.request()
  await assert.rejects(output.next(), error => error === failure)
  assert.equal(cancellations, 1)
  assert.equal(remote.ended, true)
})

import { prepareAgentLaunch } from '../acp/src/host/composition/agent-launch.ts'

test('Antigravity launches with the session sandbox preset and probes with the sandbox on', async () => {
  const config = { command: 'fixture-agent', args: ['acp', '-sandbox=true', '--sandbox=false', '--dangerously-skip-permissions', '--stdio'], env: {} }
  for (const fullAccess of [undefined, false, true, false]) {
    const { argv } = await prepareAgentLaunch('antigravity', config, undefined, fullAccess)
    assert.deepEqual(argv.filter(arg => /^-{1,2}(?:sandbox|dangerously-skip-permissions)(?:=|$)/.test(arg)),
      [fullAccess ? '--dangerously-skip-permissions' : '--sandbox'])
    assert.ok(argv.includes('--stdio'))
  }
})
