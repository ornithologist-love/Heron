import { RemoteError } from '@deepseek-ai/dsh-typert-protocol'
import { isNativeDock } from './view-mode.js'

// DSH WorkspaceController consumes complete ordered snapshots. Only the host grants access to roots.
export async function installWorkspaces(ctx, host) {
  const { info, api } = host
  const ok = value => ({ ok: true, value })
  const fail = (message, code = 'gateway/internal', details = {}) => ({ ok: false, error: new RemoteError(code, message, details) })
  // The loopback port changes on each launch. Keep the layout with its host profile.
  let layout = info.chatAccess.interactive ? await api('workspace-layout') : { pins: info.pinnedSessionIds }
  // The native sidebar already persists selection across changes of loopback origin.
  if (isNativeDock() && globalThis.__DSH_SESSION_NAVIGATION__ === undefined) {
    const selected = layout.nativeView?.selected
    if (selected && info.chats.some(chat => chat.id === selected && !chat.archived && !chat.parentSessionId))
      globalThis.__DSH_SESSION_NAVIGATION__ = { sessionId: selected }
  }
  if (!info.chatAccess.interactive && info.personalRemote) host.subscribe(() => { layout.pins = info.pinnedSessionIds })
  host.reloadLayout = () => update(async () => {
    if (info.chatAccess.interactive) layout = await api('workspace-layout')
  })
  const read = name => Array.isArray(layout[name]) ? layout[name] : []
  // Pinning and reordering both write the full layout. Compute each change after
  // the previous write settles so a failed update cannot leak into later saves.
  let pending = Promise.resolve()
  const update = change => {
    pending = pending.then(change).catch(error => fail(error.message))
    return pending
  }
  const save = async (name, value) => {
    const next = { ...layout, [name]: value }
    if (info.chatAccess.interactive) await api('workspace-layout', next, 'PUT')
    layout = next
  }
  const sortBy = (items, name) => {
    const order = new Map(read(name).map((id,i) => [id,i]))
    return items.sort((a,b) => (order.get(a) ?? Infinity) - (order.get(b) ?? Infinity))
  }
  const move = async (name, ids, id, before) => {
    const next = ids.filter(item => item !== id)
    next.splice(before && next.includes(before) ? next.indexOf(before) : next.length, 0, id)
    await save(name, next)
    return next
  }
  host.workspaceId = path => info.workspaces.find(w => w.path === path)?.id
  const unbound = globalThis.__HERON_AI_UNBOUND_WORKSPACE__
  host.unboundWorkspaceId = info.workspaces.some(w => w.id === unbound) ? unbound : undefined
  host.defaultWorkspace = () => info.chats.filter(c => !c.archived && host.workspaceId(c.workspace))
    .sort((a, b) => b.updated - a.updated).map(c => host.workspaceId(c.workspace))[0] ?? 'default'
  const row = id => {
    const w = info.workspaces.find(w => w.id === id)
    if (!w) return undefined
    const sessions = info.chats.filter(c => !c.parentSessionId && c.workspace === w.path)
    return { workspaceId: w.id, title: w.name, path: w.path,
      sessionIds: sortBy(sessions.map(c => c.id), 'order.' + id),
      createdAt: new Date(w.created || sessions.at(-1)?.updated || 0).toISOString(),
      updatedAt: new Date(sessions[0]?.updated || w.created || 0).toISOString() }
  }
  const baseline = () => ({
    // Keep the default root available to session creation, but let its chats
    // fall through to the same ungrouped section as the desktop catalog.
    items: sortBy(info.workspaces.filter(w => w.id !== host.unboundWorkspaceId).map(w => w.id), 'workspaces').map(row),
    archivedSessionIds: info.chats.filter(c => c.archived).map(c => c.id),
    pinnedSessionIds: read('pins').filter(id => info.chats.some(c => c.id === id && !c.archived)),
  })
  async function pin({sessionId}, enabled) {
    if (enabled && !info.chats.some(c => c.id === sessionId && !c.archived))
      return fail('只能置顶未归档的会话。')
    const ids = baseline().pinnedSessionIds.filter(id => id !== sessionId)
    if (enabled) ids.unshift(sessionId)
    await save('pins', ids)
    return ok({ pinnedSessionIds: ids })
  }
  async function archive({sessionId, stopActivity}, archived) {
    const chat = info.chats.find(c => c.id === sessionId)
    if (!chat) return fail('会话已移除。')
    if (archived && !stopActivity) {
      const activity = chat.active ? [{ kind: 'turn' }] : []
      const items = globalThis.heronSessionSchedules?.[sessionId]
      if (items?.length) activity.push({ kind: 'schedule', items })
      if (activity.length) return fail('请先停止会话活动。', 'workspace/session-active', { sessionId, activity })
    }
    if (archived && stopActivity) await api('chats/' + sessionId + '/stop-and-archive', {})
    else await api('chats/' + sessionId, {archived}, 'PATCH')
    await host.refresh()
    if (archived && read('pins').includes(sessionId)) await pin({sessionId}, false)
    return ok({ archivedSessionIds: baseline().archivedSessionIds })
  }
  host.remote.workspace = {
    follow: signal => host.snapshots(signal, first => ({ type: first ? 'baseline' : 'replace', value: baseline() })),
    initializeDefault: async () => {
      const id = host.defaultWorkspace()
      return ok(id === host.unboundWorkspaceId ? undefined : {workspace: row(id)})
    },
    async create({path}) {
      const id = host.workspaceId(path)
      if (id) return ok({workspace: row(id), created: false})
      try {
        const {workspace, created} = await api('workspaces', {path})
        await host.refresh()
        return ok({workspace: row(workspace.id), created})
      } catch (e) { return fail(e.message, 'workspace/invalid-path', { path }) }
    },
    async rename({workspaceId, title}) {
      try {
        await api('workspaces/' + encodeURIComponent(workspaceId), {title}, 'PATCH')
        await host.refresh()
        return ok({workspace: row(workspaceId)})
      } catch (e) { return fail(e.message) }
    },
    async delete({workspaceId}) {
      try {
        await api('workspaces/' + encodeURIComponent(workspaceId), undefined, 'DELETE')
        await host.refresh()
        return ok({deleted: true})
      } catch (e) { return fail(e.message) }
    },
    insertBefore: ({workspaceId,beforeWorkspaceId}) => update(async () => {
      const ids = baseline().items.map(w => w.workspaceId)
      return ok({ workspaceIds: await move('workspaces', ids, workspaceId, beforeWorkspaceId) })
    }),
    insertSessionBefore: ({workspaceId,sessionId,beforeSessionId}) => update(async () => {
      await move('order.' + workspaceId, row(workspaceId).sessionIds, sessionId, beforeSessionId)
      return ok({ workspace: row(workspaceId) })
    }),
    pinSession: request => update(() => pin(request, true)),
    unpinSession: request => update(() => pin(request, false)),
    archiveSession: request => update(() => archive(request, true)),
    unarchiveSession: request => update(() => archive(request, false)),
  }
  if (info.chatAccess.interactive) ctx.inject(['contextMenus', 'workspaces'], scope => {
    scope.effect(() => scope.contextMenus.register({
      id: 'heron.deleteArchived', target: 'session', order: 700,
      observe: () => [scope.workspaces.list],
      resolve: ({sessionId, displayTitle}) => scope.workspaces.list.getSnapshot().archivedSessionIds.includes(sessionId)
        ? [{id: 'delete', label: '删除本地会话', afterContent: true, run: async () => {
          if (!window.confirm('删除“' + displayTitle + '”的本地会话记录？此操作无法撤销。原 DSH 历史和运行检查点会保留。')) return
          try {
            await api('chats/' + encodeURIComponent(sessionId), undefined, 'DELETE')
            await host.refresh()
          } catch (error) { window.alert(error.message) }
        }}] : []
    }), 'MAF archived session menu')
  })
}
