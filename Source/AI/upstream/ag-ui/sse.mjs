/** Decode SSE frames, including split UTF-8, CRLF, comments and multiline data. */
export async function* readSse(body, signal) {
  const reader = body.getReader(), decoder = new TextDecoder()
  let buffer = '', data = [], event = ''
  const abort = () => { void reader.cancel(signal.reason).catch(() => {}) }
  try {
    signal?.throwIfAborted()
    signal?.addEventListener('abort', abort, { once: true })
    for (;;) {
      signal?.throwIfAborted()
      const next = await reader.read()
      signal?.throwIfAborted()
      buffer += next.done ? decoder.decode() : decoder.decode(next.value, { stream: true })
      if (next.done && buffer && !/[\r\n]$/.test(buffer)) buffer += '\n'
      for (;;) {
        const match = /\r\n|\r|\n/.exec(buffer)
        if (!match || (!next.done && match[0] === '\r' && match.index === buffer.length - 1)) break
        const line = buffer.slice(0, match.index)
        buffer = buffer.slice(match.index + match[0].length)
        if (!line) {
          if (data.length) yield { event, data: data.join('\n') }
          data = []; event = ''
        } else if (!line.startsWith(':')) {
          const colon = line.indexOf(':'), field = colon < 0 ? line : line.slice(0, colon)
          const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '')
          if (field === 'data') data.push(value)
          if (field === 'event') event = value
        }
      }
      if (next.done) { if (data.length) yield { event, data: data.join('\n') }; break }
    }
  } finally {
    signal?.removeEventListener('abort', abort)
    await reader.cancel().catch(() => {})
    reader.releaseLock()
  }
}
