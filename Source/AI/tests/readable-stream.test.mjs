// Anchor: Docs/architecture/HOST-INTEGRATION.md
import assert from 'node:assert/strict'
import test from 'node:test'
import { iterableStream } from '../packages/dsh-web/bridge/readable-stream.js'

class ReaderOnlyStream extends ReadableStream {
  values = undefined;
  [Symbol.asyncIterator] = undefined
}

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('keeps the native reader and iterator when already supported', () => {
  const native = new ReadableStream()
  const values = native.values, iterator = native[Symbol.asyncIterator]
  assert.equal(iterableStream(native), native)
  assert.equal(native.values, values)
  assert.equal(native[Symbol.asyncIterator], iterator)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('reader-only streams deliver ordered chunks and release their lock on EOF', async () => {
  const stream = new ReaderOnlyStream({
    start(c) { c.enqueue('first'); c.enqueue('second'); c.close() },
  })
  assert.equal(iterableStream(stream), stream)
  const received = []
  for await (const value of stream) received.push(value)
  assert.deepEqual(received, ['first', 'second'])
  assert.equal(stream.locked, false)
  assert.equal(new ReaderOnlyStream()[Symbol.asyncIterator], undefined)
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('preventCancel leaves unread chunks available to the next reader', async () => {
  const stream = iterableStream(new ReaderOnlyStream({
    start(c) { c.enqueue(1); c.enqueue(2); c.close() },
  }))
  for await (const item of stream.values({ preventCancel: true })) {
    assert.equal(item, 1)
    break
  }
  assert.equal(stream.locked, false)
  const reader = stream.getReader()
  assert.deepEqual(await reader.read(), { done: false, value: 2 })
  reader.releaseLock()
})

// Anchor: Docs/architecture/HOST-INTEGRATION.md
test('read and cancellation errors reach the consumer without retaining the lock', async () => {
  const broken = iterableStream(new ReaderOnlyStream({ start(c) { c.error(new Error('read failed')) } }))
  await assert.rejects(broken.values().next(), /read failed/)
  assert.equal(broken.locked, false)
  const stream = iterableStream(new ReaderOnlyStream({
    start(c) { c.enqueue(1) },
    cancel() { throw Error('cancel failed') },
  }))
  const iterator = stream.values()
  await iterator.next()
  await assert.rejects(iterator.return(), /cancel failed/)
  assert.equal(stream.locked, false)
})
