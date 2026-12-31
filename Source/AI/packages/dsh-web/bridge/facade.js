import { isNativeDock } from './view-mode.js'
import { insertWorkspaceReference } from '../clients/docking/client/conversation-draft.ts'

// The native strip owns tab membership. Only visited tabs need a live input shell.
function bindDockTabs(ctx, host, post, waitFor) {
  const tabs = new Map()
  const { sessions, workspaces, uiWorkspace } = ctx
  const ready = () => sessions.list.getSnapshot().phase === 'ready' && workspaces.list.getSnapshot().phase === 'ready'
  let queued = false
  function sync() {
    queued = false
    if (!tabs.size || !ready()) return
    const { byId } = sessions.list.getSnapshot()
    const archived = new Set(workspaces.list.getSnapshot().archivedSessionIds)
    const current = uiWorkspace.selection.getSnapshot().sessionId
    const changes = []
    for (const [sessionId, tab] of tabs) {
      const summary = byId[sessionId]
      if (summary?.origin === 'subagent') tab.parent = summary.parentId
      const isArchived = archived.has(sessionId) || archived.has(tab.parent)
      if (!summary && !isArchived) {
        // Child rows can arrive after the parent catalog and are not top-level list members.
        if (tab.parent || sessions.subagentAddress(sessionId) ||
          host.info.chats.some(chat => chat.id === sessionId || chat.subagentCatalog?.some(child => child.id === sessionId))) continue
      }
      const removed = isArchived || !summary
      if (!removed && current === sessionId && !tab.reference) {
        tab.reference = sessions.retain(sessionId, { source: 'sidebarView' })
      }
      const title = summary?.blank ? null : summary?.displayTitle ?? null
      const provider = summary?.projectionValues?.modelSelection?.next?.provider ?? null
      const key = JSON.stringify([title, provider, removed])
      if (tab.key === key) continue
      tab.key = key
      changes.push({ sessionId, title, provider, removed })
    }
    if (changes.length) post({ event: 'heron-ai-dock-tabs', tabs: changes })
  }
  // Retaining or releasing a reference publishes the session catalog synchronously.
  function schedule() {
    if (queued) return
    queued = true
    queueMicrotask(sync)
  }
  const stops = [sessions.list, workspaces.list, uiWorkspace.selection].map(source => source.subscribe(schedule))
  function register(ids) {
    const open = new Set(ids)
    for (const [id, tab] of tabs) {
      if (open.has(id)) continue
      tabs.delete(id)
      tab.reference?.release()
    }
    for (const id of open) if (!tabs.has(id)) tabs.set(id, {})
    schedule()
    return true
  }
  async function select(id) {
    await waitFor(ready, [sessions.list, workspaces.list])
    const address = sessions.subagentAddress(id)
    const archived = workspaces.list.getSnapshot().archivedSessionIds
    if (archived.includes(id) || archived.includes(address?.parentSessionId)) return false
    if (!address && !sessions.list.getSnapshot().byId[id]) return false
    uiWorkspace.openSession(address ?? id)
    return true
  }
  return { register, select, dispose() {
    for (const stop of stops) stop()
    for (const tab of tabs.values()) tab.reference?.release()
    tabs.clear()
  } }
}

// Desktop presentation contract, using DSH's existing selection and editor services.
export function installFacade(ctx, host) {
  const post = value => window.chrome?.webview?.postMessage(JSON.stringify(value))
  const lifetime = new AbortController()
  function waitFor(check, sources, signal = lifetime.signal) {
    return new Promise((resolve, reject) => {
      const stops = [], timer = setTimeout(() => finish(new Error('会话视图准备超时，请重试。')), 30000)
      let settled = false
      const finish = error => {
        if (settled) return
        settled = true
        clearTimeout(timer)
        stops.forEach(stop => stop())
        signal.removeEventListener('abort', abort)
        error ? reject(error) : resolve()
      }
      const abort = () => finish(new Error('会话视图已关闭。'))
      const update = () => { try { if (check()) finish() } catch (error) { finish(error) } }
      signal.addEventListener('abort', abort, { once: true })
      if (signal.aborted) { abort(); return }
      try {
        for (const source of sources) {
          if (settled) break
          const stop = source.subscribe(update)
          if (settled) stop(); else stops.push(stop)
        }
        update()
      } catch (error) { finish(error) }
    })
  }
  async function inputFor(sessionId, signal = lifetime.signal, target = sessionId) {
    await waitFor(() => ctx.sessions.list.getSnapshot().phase === 'ready', [ctx.sessions.list], signal)
    if (target === sessionId && !ctx.sessions.list.getSnapshot().byId[sessionId]) throw Error('目标会话不存在或已删除。')
    ctx.uiWorkspace.openSession(target)
    if (isNativeDock()) post({ event: 'heron-ai-dock-reveal', sessionId })
    const reference = ctx.sessions.retain(target, { source: 'gateway' })
    try {
      const binding = await reference.ready
      signal.throwIfAborted()
      await waitFor(() => {
        const state = binding.session.getSnapshot()
        if (state.openState === 'error') throw Error('会话加载失败。')
        return state.openState === 'open'
      }, [binding.session], signal)
      const conversation = ctx.get('conversation')
      if (!conversation) throw Error('会话输入服务尚未就绪。')
      const shell = conversation.input.shell(sessionId)
      // Read-only DSH transcripts have a continuation button and no editor root.
      if (host.info.chats.some(chat => chat.id === sessionId && chat.dshHistory)) return shell
      await waitFor(() => shell.editor.getRootElement() !== null, [
        { subscribe: update => shell.editor.registerRootListener(() => update()) },
      ], signal)
      return shell
    } finally { reference.release() }
  }
  async function selection() {
    await waitFor(() => ctx.sessions.list.getSnapshot().phase === 'ready' && ctx.workspaces.list.getSnapshot().phase === 'ready', [ctx.sessions.list, ctx.workspaces.list])
    let { sessionId } = ctx.uiWorkspace.selection.getSnapshot()
    if (!sessionId) { sessionId = await ctx.sessions.create({}); ctx.uiWorkspace.openSession(sessionId) }
    return { sessionId }
  }
  async function open(value) {
    if (typeof value?.sessionId !== 'string') throw Error('无效的会话视图参数。')
    if (!ctx.sessions.list.getSnapshot().byId[value.sessionId]) {
      await host.refresh()
      await ctx.sessions.refresh()
    }
    await inputFor(value.sessionId)
    return { sessionId: value.sessionId }
  }
  async function selectSubagent({ parentSessionId, childSessionId }) {
    if (!parentSessionId || !childSessionId) throw Error('无效的子会话参数。')
    let address = ctx.sessions.subagentAddress(childSessionId)
    if (!address) {
      await host.refresh()
      await ctx.sessions.refresh()
      address = ctx.sessions.subagentAddress(childSessionId)
    }
    if (address?.parentSessionId !== parentSessionId || address.mode !== 'one-shot') {
      throw Error('该会话中未找到对应的子任务。')
    }
    ctx.uiWorkspace.openSession(address)
    if (isNativeDock()) post({ event: 'heron-ai-dock-reveal', sessionId: childSessionId })
    return true
  }
  function isSessionVisible(value) {
    if (typeof value?.sessionId !== 'string' || document.hidden) return false
    // Split panes leave all their selected tabs visible, regardless of which pane has focus.
    return Array.from(document.querySelectorAll('[data-conversation-content][data-conversation-session]')).some(node => {
      if (node.dataset.conversationSession !== value.sessionId || node.closest('[hidden], [inert], [aria-hidden="true"]')) return false
      if (typeof node.checkVisibility === 'function'
        ? !node.checkVisibility({ visibilityProperty: true, opacityProperty: true })
        : getComputedStyle(node).visibility !== 'visible') return false
      const rect = node.getBoundingClientRect()
      return rect.width > 0 && rect.height > 0 && rect.right > 0 && rect.bottom > 0 &&
        rect.left < window.innerWidth && rect.top < window.innerHeight
    })
  }
  function capture() {
    const input = ctx.get('conversation')?.input
    if (!input) return { canRelease: false }
    const selection = ctx.uiWorkspace.selection.getSnapshot()
    for (const id of new Set([...ctx.sessions.list.getSnapshot().ids, selection.sessionId].filter(Boolean))) {
      if (!ctx.sessions.binding(id)) continue
      const shell = input.shell(id), state = shell.state.getSnapshot()
      if (state.attachmentIds.length || !['plain', 'claimed'].includes(state.phase)) return { canRelease: false }
      shell.actions.persistDraft()
    }
    const draft = selection.sessionId && ctx.sessions.binding(selection.sessionId)
      ? input.shell(selection.sessionId).draftSnapshot : undefined
    return { canRelease: true, selection, sessionId: selection.sessionId, draft }
  }
  async function restore(value) {
    const selected = value?.selection ?? value
    if (selected?.sessionId) {
      const shell = await inputFor(selected.sessionId, lifetime.signal, selected.subagentAddress ?? selected.sessionId)
      if (value.draft !== undefined) shell.setDraft(value.draft)
    }
    return {}
  }
  return ctx.effect(() => {
    const transfers = new Map()
    const cancel = id => { transfers.get(id)?.abort(); transfers.delete(id) }
    const transfer = async request => {
      if (typeof request?.id !== 'string') throw Error('无效的会话转接请求。')
      cancel(request.id)
      const controller = new AbortController()
      transfers.set(request.id, controller)
      const signal = AbortSignal.any([lifetime.signal, controller.signal])
      try {
        if (typeof request.sessionId !== 'string' || typeof request.draft !== 'string') throw Error('无效的会话转接参数。')
        const preview = await host.api('automation/' + encodeURIComponent(request.sessionId), undefined, 'GET', signal)
        const model = preview.model || host.info.models.find(m => !m.externalProtocol)?.id
        if (!model) throw Error('请先在设置中添加模型。')
        const chat = await host.api('chats', { automation: preview.automation, model,
          workspace: preview.workspace || 'default', readOnly: true, preview: true }, 'POST', signal)
        await host.refresh()
        await ctx.sessions.refresh()
        const shell = await inputFor(chat.id, signal)
        signal.throwIfAborted()
        shell.setDraft(request.draft)
        post({ event: 'heron-ai-chat-transfer-result', id: request.id, ok: true })
      } catch (error) { post({ event: 'heron-ai-chat-transfer-result', id: request.id, ok: false, error: error.message }) }
      finally { if (transfers.get(request.id) === controller) transfers.delete(request.id) }
    }
    let menu, menuKey
    async function resolveMenu({ kind, id, key }) {
      menuKey = key
      menu?.dispose()
      menu = undefined
      const item = kind === 'workspace'
        ? ctx.workspaces.list.getSnapshot().items.find(row => row.workspaceId === id)
        : ctx.sessions.list.getSnapshot().byId[id]
      if (!item || item.blank) return []
      const value = kind === 'workspace'
        ? { workspaceId: id, displayTitle: item.title, path: item.path }
        : { sessionId: id, displayTitle: item.displayTitle ?? item.title ?? '' }
      const current = menu = ctx.contextMenus.resolve({ kind, value })
      await current.ready
      if (menu !== current) return []
      return current.source.getSnapshot()
    }
    async function sidebarForm(action, value) {
      const event = new CustomEvent('heron-' + action, { cancelable: true, detail: value })
      if (window.dispatchEvent(event)) throw Error('当前工作区操作不可用')
      return (await value.result) ?? true
    }
    const dock = isNativeDock() ? bindDockTabs(ctx, host, post, waitFor) : null
    const bridge = { request: async request => {
      try {
        const value = request.action === 'selection' ? await selection()
          : request.action === 'dock-tabs' && dock ? dock.register(request.value)
          : request.action === 'dock-select' && dock ? await dock.select(request.value)
          : request.action === 'dock-file-reference' && isNativeDock() ? (await inputFor(request.value.sessionId),
              insertWorkspaceReference(ctx, request.value.sessionId, request.value.path, request.value.isDir === true))
          : request.action === 'codex-history' ? window.dispatchEvent(new Event('heron-codex-history'))
          : request.action === 'fleet-dialog' && host.fleet ? (await host.refresh(), host.fleet.show(request.value))
          : request.action === 'open' ? await open(request.value)
          : request.action === 'is-session-visible' ? isSessionVisible(request.value)
          : ['sidebar-rename', 'sidebar-icon', 'sidebar-confirm'].includes(request.action) ? await sidebarForm(request.action, request.value)
          : request.action === 'sidebar-menu' ? await resolveMenu(request.value)
          : ['sidebar-open', 'sidebar-drop', 'sidebar-row', 'sidebar-connectors', 'sidebar-view', 'sidebar-add', 'sidebar-create'].includes(request.action)
            ? window.dispatchEvent(new CustomEvent('heron-sidebar-command', { detail: request }))
          : request.action === 'sidebar-command' ? (menuKey === request.value.key && menu?.select(request.value.id), true)
          : request.action === 'sidebar-dismiss' ? (menuKey === request.value.key && menu?.dispose(), true)
          : request.action === 'select-session' ? (ctx.uiWorkspace.openSession(request.value), true)
          : request.action === 'select-subagent' ? await selectSubagent(request.value)
          : request.action === 'toggle-workspace' ? window.dispatchEvent(new CustomEvent('heron-toggle-workspace', { detail: request.value }))
          : request.action === 'new-session' ? (ctx.uiWorkspace.startSession(), true)
          : request.action === 'settings-refresh' ? (await host.refresh(), await host.reloadPreferences(), host.emit('plugin-manager/changed'), true)
          : request.action === 'settings' ? (ctx.settingsShell.open(request.value?.section), true)
          : request.action === 'capture' ? capture()
          : request.action === 'restore' ? await restore(request.value) : (() => { throw Error('未知的会话视图操作。') })()
        post({ event: 'heron-ai-presentation-result', id: request.id, ok: true, value })
      } catch (error) { post({ event: 'heron-ai-presentation-result', id: request.id, ok: false, error: error.message }) }
    } }
    window.heronAIPresentation = bridge
    let lastDockSession
    const reportDockSession = () => {
      const sessionId = ctx.uiWorkspace.selection.getSnapshot().sessionId ?? null
      const summary = sessionId ? ctx.sessions.list.getSnapshot().byId[sessionId] : null
      const title = summary?.blank ? null : summary?.displayTitle ?? null
      const provider = summary?.projectionValues?.modelSelection?.next?.provider ?? null
      const key = JSON.stringify([sessionId, title, provider])
      if (lastDockSession === key) return
      lastDockSession = key
      post({ event: 'heron-ai-dock-session', sessionId, title, provider })
    }
    const stopDockSelection = isNativeDock() ? ctx.uiWorkspace.selection.subscribe(reportDockSession) : null
    const stopDockSummary = stopDockSelection ? ctx.sessions.list.subscribe(reportDockSession) : null
    if (stopDockSelection) reportDockSession()
    window.addEventListener('heron-workspaces-changed', event => {
      if (event.detail) {
        window.heronSessionSchedules = event.detail
        window.dispatchEvent(new Event('heron-schedules-changed'))
      }
      void host.reloadLayout().then(() => host.refresh()).catch(error => console.warn('Workspace refresh failed', error))
    }, { signal: lifetime.signal })
    window.heronAIOpenAutomationSession = transfer
    window.heronAICancelAutomationSession = cancel
    post({ event: 'heron-ai-presentation-ready' })
    post({ event: 'heron-ai-chat-ready' })
    return () => {
      menu?.dispose()
      stopDockSelection?.()
      stopDockSummary?.()
      dock?.dispose()
      lifetime.abort(); transfers.clear()
      if (window.heronAIPresentation === bridge) delete window.heronAIPresentation
      if (window.heronAIOpenAutomationSession === transfer) delete window.heronAIOpenAutomationSession
      if (window.heronAICancelAutomationSession === cancel) delete window.heronAICancelAutomationSession
    }

  }, 'heron: desktop presentation')
}
