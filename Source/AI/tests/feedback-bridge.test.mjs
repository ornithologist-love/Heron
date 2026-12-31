// Anchor: Docs/architecture/dsh-customization.md#session-and-message-feedback
import assert from 'node:assert/strict'
import test from 'node:test'
import { installFeedback } from '../packages/dsh-web/bridge/feedback.js'

const rpc = fn => async (...args) => ({ ok: true, value: await fn(...args) })

test('feedback Remotes do not call the host for unsupported views or sessions', async () => {
  const calls = []
  const host = { info: { feedbackSupported: false }, remote: {}, api: (...args) => calls.push(args) }
  const chats = new Map([['sample', { feedbackSupported: true }]])
  installFeedback(host, chats, rpc)
  assert.equal(host.feedbackAvailable('sample'), false)
  assert.deepEqual(host.remote, {})
  host.info.feedbackSupported = true
  installFeedback(host, chats, rpc)
  const { sessionFeedback, messageFeedback } = host.remote
  assert.equal((await messageFeedback.list({ sessionId: 'missing' })).value.error.code, 'session-not-found')
  assert.deepEqual(calls, [])
  await sessionFeedback.record({ sessionId: 'sample', text: 'note' })
  const target = { messageId: 'turn/1', ifVersion: 'revision' }
  await messageFeedback.put({ sessionId: 'sample', ...target, rating: 'positive' })
  await messageFeedback.delete({ sessionId: 'sample', ...target })
  await messageFeedback.list({ sessionId: 'sample' })
  assert.deepEqual(calls, [
    ['chats/sample/feedback', { text: 'note' }, 'POST'],
    ['chats/sample/feedback/messages', { ...target, rating: 'positive' }, 'PUT'],
    ['chats/sample/feedback/messages/retract', target, 'POST'],
    ['chats/sample/feedback/messages', undefined, 'GET'],
  ])
})
