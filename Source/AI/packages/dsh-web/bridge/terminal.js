import { iterableStream } from './readable-stream.js'
import { RemoteError } from '@deepseek-ai/dsh-typert-protocol'

const rpc = fn => async (...args) => {
  try { return { ok: true, value: await fn(...args) } }
  catch (error) { return { ok: false, error: error instanceof RemoteError ? error : new RemoteError('gateway/internal', error.message, {}) } }
}

// One physical controller attachment. Reads follow the renderer's pace, while
// ordered input acknowledgements can arrive during an outstanding long poll.
function stream(parent, pull, input) {
  const stop = new AbortController()
  const { signal } = stop
  let output, ended = false, writes = Promise.resolve()
  const dispose = () => finish()
  function finish(error) {
    if (signal.aborted) return
    parent?.removeEventListener('abort', dispose)
    stop.abort()
    if (error) output.error(error)
    else output.close()
  }
  const emit = frame => { if (!signal.aborted) output.enqueue(frame) }
  const frames = new ReadableStream({
    start(controller) {
      output = controller
      if (parent?.aborted) dispose()
      else parent?.addEventListener('abort', dispose, { once: true })
    },
    async pull() {
      try { await pull(signal, emit) }
      catch (error) { finish(error) }
    }
  }, { highWaterMark: 0 })
  return {
    async *[Symbol.asyncIterator]() {
      try { yield* iterableStream(frames).values({ preventCancel: true }) }
      finally { dispose() }
    },
    send(item) {
      if (signal.aborted || ended || !input) throw Error('终端输入已关闭。')
      writes = writes.then(async () => {
        if (signal.aborted) return
        await input(item, signal)
        emit({ type: 'ack', sequence: item.sequence })
      }).catch(finish)
    },
    end() { ended = true },
    dispose
  }
}

function attachment(request, id, parent) {
  let offset = 0, sequence = 0, last, closed = false
  return stream(parent, async (signal, emit) => {
    while (!closed && !signal.aborted) {
      const result = await request('read', { id, offset }, signal)
      const { data, info } = result
      offset = result.offset
      closed = result.closed
      const writable = !closed && info.state === 'running'
      const signature = JSON.stringify(info)
      if (last === undefined) {
        emit({ type: 'snapshot', screen: data, sequence, info, writable })
      } else {
        if (data) emit({ type: 'output', sequence: ++sequence, data })
        if (last !== signature || closed) emit({ type: 'state', info, writable })
        else if (!data) continue
      }
      last = signature
      // A closed process leaves the final screen attached until tab disposal.
      return
    }
  }, (item, signal) => {
    if (item.type === 'write') return request('write', { id, data: item.data }, signal)
    if (item.type === 'resize') return request('resize', { id, cols: item.cols, rows: item.rows }, signal)
    throw Error('未知终端命令。')
  })
}

export function installTerminal(ctx, host) {
  const session = sid => (method, payload, signal) =>
    host.api('terminals/' + encodeURIComponent(sid) + '/' + method, payload, 'POST', signal)
  function blocked(sid) {
    if (host.info.gatewayOnly || !host.info.terminalSupported) return '终端仅支持 Windows 本机宿主。'
    if (!host.info.chats.some(chat => chat.id === sid && !chat.archived && chat.permission === 'danger-full-access'))
      return '本机终端需要先在当前会话确认完全权限。'
  }
  const allowed = sid => !blocked(sid)
  function check(sid) {
    const reason = blocked(sid)
    if (reason) throw Error(reason)
  }

  // Only an explicit new tab or "New terminal" click issues a one-use launch.
  // Restored layouts may reattach by binding but can never allocate a shell.
  const launches = new Map()
  ctx.provide('terminalAccess', {
    blocked, subscribe: host.subscribe,
    request(sid, contentId) {
      if (allowed(sid)) launches.set(contentId, sid)
    },
  })
  host.subscribe(() => {
    for (const [contentId, sid] of launches) if (!allowed(sid)) launches.delete(contentId)
  })
  host.remote.terminal = {
    environment: rpc((sid, signal) => {
      check(sid)
      return session(sid)('environment', {}, signal)
    }),
    shells: rpc((sid, signal) => allowed(sid) ? session(sid)('shells', {}, signal) : []),
    list: rpc(sid => allowed(sid) ? session(sid)('list', {}) : []),
    create: rpc((sid, payload, signal) => {
      check(sid)
      signal?.throwIfAborted()
      const controller = ctx.get('webTerminals')
      for (const [contentId, owner] of launches) {
        if (owner === sid && controller.boundTerminal(sid, contentId) === payload.id) {
          launches.delete(contentId)
          return session(sid)('create', payload, signal)
        }
      }
      throw new RemoteError('terminal/unavailable', '请点击新建终端。', {})
    }),
    close: rpc((sid, id) => allowed(sid) ? session(sid)('close', { id }) : undefined),
    rename: rpc((sid, id, title) => session(sid)('rename', { id, title })),
    attach: (sid, id, signal) => attachment(session(sid), id, signal),
    retain(sid, id, parent) {
      // MAF retains each process until explicit close or loss of full access.
      let held = false
      return stream(parent, async (signal, emit) => {
        if (held) return
        const list = await session(sid)('list', {}, signal)
        if (!list.some(terminal => terminal.id === id))
          throw new RemoteError('terminal/unavailable', '终端已关闭。', {})
        held = true
        emit({ type: 'retained' })
      })
    },
    watch(sid, parent) {
      let last
      return stream(parent, async (signal, emit) => {
        while (!signal.aborted) {
          const list = allowed(sid) ? await session(sid)('list', {}, signal) : []
          const signature = JSON.stringify(list)
          if (signature !== last) {
            last = signature
            emit(list)
            return
          }
          await new Promise(resolve => {
            const timer = setTimeout(done, 1200)
            function done() {
              clearTimeout(timer)
              signal.removeEventListener('abort', done)
              resolve()
            }
            signal.addEventListener('abort', done, { once: true })
          })
        }
      })
    }
  }
}
