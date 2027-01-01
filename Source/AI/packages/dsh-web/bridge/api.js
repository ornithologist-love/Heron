const url = new URL(location.href)
const mounted = /\/machines\/[a-f0-9]{32}\/$/.test(url.pathname)
const embedded = !mounted && window.parent !== window ? globalThis.__HERON_AI_EMBEDDED__ : null
export const remoteHost = embedded?.id ?? null
export const remoteWorkspace = mounted || remoteHost !== null
const localPath = path => typeof path === 'string' && /^\/(?!\/)[a-zA-Z0-9_/-]+$/.test(path)
if (remoteHost !== null && (!localPath(embedded.apiBase) || !embedded.apiBase.endsWith('/') ||
    (embedded.controlPath != null && !localPath(embedded.controlPath)))) throw Error('Invalid embedded host routes')
const base = mounted ? './api/' : remoteHost !== null ? embedded.apiBase : '/api/'
const key = !mounted && (url.searchParams.get('auth') || sessionStorage.getItem('heron-key'))
if (key) sessionStorage.setItem('heron-key', key)
if (url.searchParams.has('auth')) {
  url.searchParams.delete('auth')
  history.replaceState(null, '', url)
}
document.documentElement.toggleAttribute('data-mobile', url.searchParams.has('mobile') || (mounted && matchMedia('(max-width: 760px)').matches))
const headers = { 'Content-Type': 'application/json' }
if (mounted || remoteHost) headers['X-Heron-Tab'] = crypto.randomUUID()
if (key) headers.Authorization = 'Bearer ' + key
export const single = location.hash === '#heron-ai-view=session' || url.searchParams.get('view') === 'session'

export async function api(path, data, method = data ? 'POST' : 'GET', signal) {
  const r = await fetch(base + path, data instanceof Blob
    ? { method, headers: { ...headers, 'Content-Type': 'application/octet-stream' }, body: data, signal }
    : { method, headers, body: JSON.stringify(data), signal })
  if (!r.ok) {
    const body = await r.json().catch(() => null)
    throw Object.assign(Error(body?.error ||
      (r.status === 401 ? '请通过宿主重新打开会话。' : '操作未完成，请刷新后重试。')), { code: body?.code })
  }
  if (r.headers.get('content-type') === 'application/octet-stream') return r.blob()
  return r.status !== 204 ? r.json() : undefined
}

export async function* accountChanges(signal) {
  const response = await fetch(base + 'account/watch', { headers, signal })
  if (!response.ok || !response.body) throw Error('Account stream unavailable')
  let text = ''
  for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
    text += chunk
    const events = text.split('\n\n')
    text = events.pop()
    for (const event of events) if (event.startsWith('data: ')) yield JSON.parse(event.slice(6))
  }
}

const frame = remoteHost || mounted ? new AbortController() : undefined
if (frame) window.addEventListener('pagehide', event => {
  if (!event.persisted) frame.abort()
})

export async function* directoryChanges(id, paths, signal) {
  if (signal.aborted || frame) return
  const url = new URL('/file-stream/' + encodeURIComponent(id), location.href)
  url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:'
  const socket = new WebSocket(url, ['heron-files', key])
  const frames = new ReadableStream({
    start(controller) {
      socket.onopen = () => socket.send(JSON.stringify(paths))
      socket.onmessage = ({ data }) => controller.enqueue(JSON.parse(data))
      socket.onclose = () => controller.close()
    }
  })
  const close = () => socket.close()
  signal.addEventListener('abort', close, { once: true })
  try {
    for await (const frame of frames) {
      if (signal.aborted) return
      yield frame
    }
  } finally {
    signal.removeEventListener('abort', close)
    socket.onmessage = socket.onclose = null
    close()
  }
}

function localStream(id, update, signal) {
  return new Promise(resolve => {
    const url = new URL('/chat-stream/' + encodeURIComponent(id), location.href)
    url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:'
    const socket = new WebSocket(url, ['heron-chat', key])
    const close = () => socket.close()
    signal.addEventListener('abort', close, { once: true })
    socket.onmessage = event => {
      if (signal.aborted) return
      try { update(JSON.parse(event.data)) }
      catch (error) { console.error('Chat event failed', error); close() }
    }
    socket.onclose = () => {
      signal.removeEventListener('abort', close)
      resolve()
    }
  })
}

export function follow(id, update, offline) {
  const stop = new AbortController()
  const signal = frame ? AbortSignal.any([frame.signal, stop.signal]) : stop.signal
  async function listen() {
    let retry = false
    while (!signal.aborted) {
      try {
        if (!frame) await localStream(id, update, signal)
        else await remoteStream(retry)
      } catch {
        // A dropped stream follows the same reconnect path as clean EOF.
      }
      if (signal.aborted) return
      retry = true
      offline()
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
  }
  async function remoteStream(retry) {
    // The host can close the stream before the parent's next catalog
    // refresh removes the frame. Check the local switch before reopening.
    if (retry && embedded?.controlPath) {
      const control = await fetch(embedded.controlPath, { headers, signal })
      if (!control.ok) throw Error('无法确认远程连接状态。')
      if (!(await control.json()).enabled) return stop.abort()
    }
    const res = await fetch(base + 'chats/' + id + '/events', { headers, signal })
    if (!res.ok) throw Error('会话不可用')
    let text = ''
    for await (const chunk of res.body.pipeThrough(new TextDecoderStream())) {
      if (signal.aborted) return
      text += chunk
      const events = text.split('\n\n')
      text = events.pop()
      for (const line of events) if (line.startsWith('data: ')) update(JSON.parse(line.slice(6)))
    }
  }
  void listen()
  return () => stop.abort()
}

export async function attachment(file) {
  if (file.size > 8 * 1024 * 1024) throw Error('单个文件最大 8 MB。')
  const mediaType = file.type.startsWith('image/') ? file.type : 'text/plain'
  const base64 = await new Promise((resolve, reject) => {
    const reader = new FileReader()
    reader.onerror = () => reject(reader.error)
    reader.onload = () => resolve(reader.result.split(',')[1])
    reader.readAsDataURL(file)
  })
  return { name: file.name, mediaType, base64 }
}
