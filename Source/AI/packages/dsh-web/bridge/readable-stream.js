// Some WKWebView versions expose getReader() without async iteration. Keep
// the original stream and its locking/cancellation contract local to this bridge.
export function iterableStream(stream) {
  if (typeof stream.values !== 'function')
    Object.defineProperty(stream, 'values', { value: readerValues, configurable: true })
  if (typeof stream[Symbol.asyncIterator] !== 'function')
    Object.defineProperty(stream, Symbol.asyncIterator, { value: stream.values, configurable: true })
  return stream
}

async function* readerValues({ preventCancel = false } = {}) {
  const reader = this.getReader()
  let yielding = false
  try {
    while (true) {
      const { done, value } = await reader.read()
      if (done) return
      yielding = true
      yield value
      yielding = false
    }
  } finally {
    // Only early consumer exit cancels the source. EOF and read errors don't.
    const cancelled = yielding && !preventCancel ? reader.cancel() : undefined
    reader.releaseLock()
    await cancelled
  }
}
