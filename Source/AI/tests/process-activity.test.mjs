// Anchor: Docs/architecture/ARCHITECTURE.md
import test from 'node:test'
import assert from 'node:assert/strict'
import { ProcessActivity } from '../packages/dsh-web/bridge/process-activity.js'

const call = (text, args, toolOutput, status = 'completed') => ({ text, toolInput: JSON.stringify(args), toolOutput, status })

test('process receipts update one card, without rendering receipt text as stdout', () => {
  const activity = new ProcessActivity()
  const pos = { turn: 1, step: 2 }
  const launch = call('exec_command', { cmd: 'echo fruit' }, 'session_id=42 running\r\nfirst\n')
  const job = activity.start(launch, 'launch', pos, 1)
  activity.settle(job, launch)
  assert.deepEqual(activity.snapshot(job), { id: 'launch', kind: 'command', title: 'echo fruit', status: 'running', started: 1,
    detail: 'first\n', terminal: { sessionId: '42' } })
  const buffered = call('write_stdin', { session_id: 42, chars: '' }, 'session_id=42 exit_code=7 timed_out=False more_output=True\nsecond\n')
  assert.equal(activity.start(buffered, 'poll-1', pos, 2), job)
  activity.settle(job, buffered)
  assert.equal(job.status, 'running')
  const final = call('write_stdin', { session_id: 42, chars: '' }, 'exit_code=7 timed_out=False\nthird')
  assert.equal(activity.start(final, 'poll-2', pos, 3), job)
  activity.settle(job, final)
  assert.equal(activity.jobs.size, 0)
  assert.deepEqual(activity.snapshot(job), { id: 'launch', kind: 'command', title: 'echo fruit', status: 'failed', started: 1,
    detail: 'first\nsecond\nthird', terminal: { sessionId: '42', exitCode: 7 } })
  assert.equal(activity.start(final, 'later-turn', pos, 4).callId, 'later-turn')
})

test('process output is bounded and cancellation is not presented as a clean exit', () => {
  const activity = new ProcessActivity()
  const item = call('exec_command', { cmd: 'read fixture' }, 'exit_code=0 timed_out=False cancelled=True\n' + 'x'.repeat(20000))
  const job = activity.start(item, 'launch', { turn: 1, step: 1 }, 1)
  activity.settle(job, item)
  const snapshot = activity.snapshot(job)
  assert.equal(snapshot.status, 'interrupted')
  assert.ok(snapshot.detail.startsWith('…\n'))
  assert.ok(snapshot.detail.length < 17000)
})

test('a denied call or a closed turn without a process receipt never looks successful', () => {
  for (const [source, expected] of [['denied', 'failed'], ['running', 'interrupted'], ['completed', 'failed']]) {
    const activity = new ProcessActivity()
    const item = call('run_shell', { command: 'fixture' }, undefined, source)
    const job = activity.start(item, 'launch', { turn: 1, step: 1 }, 1)
    activity.settle(job, item)
    assert.equal(activity.snapshot(job).status, expected)
    assert.equal(activity.snapshot(job).terminal.exitCode, undefined)
    if (source === 'denied') assert.equal(activity.snapshot(job).detail, '已拒绝')
  }
})

test('a denied or errored write_stdin follow-up does not tear down a live yielded session', () => {
  const activity = new ProcessActivity()
  const pos = { turn: 1, step: 1 }
  const launch = call('exec_command', { cmd: 'sleep 10' }, 'session_id=99 running\nstarted\n')
  const job = activity.start(launch, 'launch', pos, 1)
  activity.settle(job, launch, true)
  const deniedWrite = call('write_stdin', { session_id: 99, chars: 'x' }, undefined, 'denied')
  assert.equal(activity.start(deniedWrite, 'poll-1', pos, 2), job)
  activity.settle(job, deniedWrite, false)
  assert.equal(activity.jobs.get('99'), job)
  assert.equal(activity.snapshot(job).status, 'running')
  assert.match(activity.snapshot(job).detail, /已拒绝/)
})
