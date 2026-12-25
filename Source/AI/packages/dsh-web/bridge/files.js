import { RemoteError } from '@deepseek-ai/dsh-typert-protocol'
import { directoryChanges, remoteHost, remoteWorkspace } from './api.js'

// WorkspaceFiles receives the DSH session identifier, which is the Web chat ID.
// The server resolves (and reauthorizes) its workspace on every request.
export function installFiles(ctx, host) {
  const fail = (code, message, details) => ({ ok: false, error: new RemoteError(code, message, details) })
  const unavailable = path => fail('directory-picker/unreadable', '请在已授权工作区的会话中浏览。', { path })
  const ownerChatId = id => host.info.chats.find(chat => chat.id === id || chat.subagentCatalog?.some(child => child.id === id))?.id
  async function request(id, action, path, signal, range = {}) {
    try {
      const chatId = ownerChatId(id)
      if (!chatId) return unavailable(path)
      const value = await host.api('chats/' + encodeURIComponent(chatId) + '/files/' + action,
        { path, offset: range.offset, limit: range.limit }, 'POST', signal)
      return { ok: true, value }
    } catch (error) {
      if (action === 'directories') return unavailable(path)
      const code = error.message?.startsWith('workspace-file/') ? error.message : 'workspace-file/outside-workspace'
      return fail(code, '无法在当前工作区读取该路径。', { path, limit: 1024 * 1024 })
    }
  }

  ctx.provide('workspaceFileActions', {
    get remoteWorkspace() { return remoteWorkspace || host.info.personalRemote === true || host.info.sharedRemote === true },
    canReveal: () => host.info.fileRevealSupported === true,
    async stat(sessionId, path, signal) {
      const result = await request(sessionId, 'stat', path, signal)
      return result.ok ? result.value.absolutePath : undefined
    },
    download: (sessionId, path, signal) => host.api('sidebar/fs.download', { sessionId: ownerChatId(sessionId) ?? sessionId, path }, 'POST', signal),
    async preview(sessionId, path, signal) {
      const result = await readBytes(sessionId, path, {}, signal)
      if (!result.ok) throw result.error
      return result.value.data
    },
    reveal: (sessionId, path, signal) => host.api('chats/' + encodeURIComponent(ownerChatId(sessionId) ?? sessionId) + '/files/reveal',
      { path }, 'POST', signal),
  })

  async function readBytes(id, path, options, signal) {
    if (options.baseFile !== undefined || options.range !== undefined)
      return fail('workspace-file/unsupported', '此宿主不支持带基准文档或区间的预览读取。', { path })
    const result = await request(id, 'bytes', path, signal)
    if (!result.ok) return result
    const { data, ...stat } = result.value
    return { ok: true, value: { ...stat, data: Uint8Array.fromBase64(data), offset: 0, eof: true } }
  }
  host.remote.workspaceFiles = {
    list: (id, path, signal) => request(id, 'list', path, signal),
    stat: (id, path, signal) => request(id, 'stat', path, signal),
    read: (id, path, range, signal) => request(id, 'read', path, signal, range),
    readBytes,
    async *changes(id, path, signal) {
      const chatId = ownerChatId(id)
      if (!remoteHost && !host.info.gatewayOnly && chatId) {
        yield* directoryChanges(chatId, [path], signal)
        if (signal.aborted) return
      }
      throw new RemoteError('workspace-file/watch-unsupported', '请手动刷新目录。', { path })
    },
  }

  const native = host.info.localPicker && window.chrome?.webview?.postMessage
  let pending
  const pick = () => {
    if (pending) return pending.promise
    const requestId = crypto.randomUUID()
    const deferred = Promise.withResolvers()
    pending = { requestId, ...deferred }
    try { window.chrome.webview.postMessage({event: 'heron-ai-pick-workspace', requestId}) }
    catch (error) { pending = undefined; deferred.reject(error) }
    return deferred.promise
  }
  if (native) {
    globalThis.heronWorkspacePicked = (id, path, error) => {
      if (!pending || pending.requestId !== id) return
      const current = pending
      pending = undefined
      if (error) current.reject(new Error(error))
      else current.resolve(path)
    }
    ctx.effect(() => () => {
      delete globalThis.heronWorkspacePicked
      pending?.resolve(null)
    }, 'MAF native directory picker')
    // Use the same React instance as the DSH renderer. The browser flow remains available outside the desktop.
    ctx.inject(['modules', 'slots', 'uiWorkspace'], async scope => {
      const { useEffect, useRef } = await scope.modules.import('react')
      function PickDirectory(props) {
        const latest = useRef(props)
        latest.current = props
        useEffect(() => {
          if (!props.open || props.busy) return
          let active = true
          void pick().then(path => {
            if (active) path ? latest.current.onPicked(path) : latest.current.onCancel()
          }, error => { if (active) latest.current.onError(error.message) })
          return () => { active = false }
        }, [props.open, props.busy])
        return null
      }
      for (const name of ['conversation.hero.workspace.directoryFlow', 'sidebar.workspaces.directoryFlow', 'workspace.picker.directoryFlow'])
        scope.slots.inject(name, () => scope.slots.register({name, priority: 0, inject: () => ({})}, PickDirectory))
    })
  }

  host.remote.directoryPicker = {
    async pick() {
      if (!native) return fail('directory-picker/unavailable', '请选择已授权的目录。', {capability: 'pick'})
      try { return {ok: true, value: await pick()} }
      catch { return unavailable(undefined) }
    },
    async list(path, signal) {
      const { workspaces, gatewayOnly } = host.info
      if (gatewayOnly || !workspaces.length) return unavailable(path)
      if (path == null && workspaces.length > 1) {
        const entries = workspaces.map(w => ({ path: w.path, name: w.name, hidden: false }))
        const home = entries[0].path
        return { ok: true, value: { path: home, home, entries, crumbs: [entries[0]], truncated: false } }
      }
      try {
        const value = await host.api('directories', {path: path ?? workspaces[0].path}, 'POST', signal)
        return {ok: true, value}
      } catch { return unavailable(path) }
    },
  }
}
