import type { Context } from '@deepseek-ai/cordis'
import type { ISessions } from '@deepseek-ai/dsh-api-session-controller/client'
import type { IWorkspaces } from '@deepseek-ai/dsh-api-workspace-controller/client'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { SessionArchiveConfirmRequest, SessionArchiveConfirmProps } from '../contract/slots.ts'
import type { activityLine as formatActivity } from './ArchiveSession.tsx'

// Only the operation that issued a native prompt can be confirmed. The Web
// modal owns separate state and shares the existing archive and stop handlers.
export function registerDesktopConfirmations(
  ctx: Context, sessions: ISessions, workspaces: IWorkspaces, t: SessionArchiveConfirmProps['t'],
  tryArchive: (id: SessionId) => Promise<SessionArchiveConfirmRequest | undefined>,
  unarchiveSession: (id: SessionId) => void, stopAndArchiveSession: (id: SessionId) => Promise<void>,
  activityLine: typeof formatActivity,
) {
  const pending = new Map<string, () => Promise<void>>()
  const handle = (event: Event) => {
    const detail = (event as CustomEvent).detail
    const { key, id, operation, accepted } = detail
    if (typeof key !== 'string' || !key) return
    event.preventDefault()
    detail.result = (async () => {
      if (operation === 'settle') {
        const commit = pending.get(key)
        pending.delete(key)
        if (accepted === true && commit) await commit()
        return
      }
      if (operation === 'delete') {
        const workspace = workspaces.list.getSnapshot().items.find(row => row.workspaceId === id)
        if (!workspace || !ctx.remoteAccess.source('workspace', id, 'workspace/delete').getSnapshot()) return
        pending.set(key, async () => {
          if (ctx.remoteAccess.source('workspace', id, 'workspace/delete').getSnapshot()) await workspaces.delete(id)
        })
        return { title: t('delete.workspace'), message: t('delete.desc', { name: detail.title }),
          confirm: t('delete.workspace'), cancel: t('cancel') }
      }
      if (operation !== 'archive' || !sessions.list.getSnapshot().byId[id]) return
      const archived = workspaces.list.getSnapshot().archivedSessionIds.includes(id)
      if (archived !== detail.archived || !ctx.remoteAccess.source('session', id,
        archived ? 'workspace/unarchiveSession' : 'workspace/archiveSession').getSnapshot()) return
      if (archived) { unarchiveSession(id); return }
      const request = await tryArchive(id)
      if (!request) return
      pending.set(key, async () => {
        if (ctx.remoteAccess.source('session', id, 'workspace/archiveSession').getSnapshot())
          await stopAndArchiveSession(id)
      })
      return { title: t('archive.confirm.title'), confirm: t('archive.confirm.action'), cancel: t('cancel'),
        message: [t('archive.confirm.desc', { title: request.displayTitle }),
          ...request.activity.map(entry => activityLine(entry, t))].join('\n') }
    })()
  }
  window.addEventListener('heron-sidebar-confirm', handle)
  return () => { pending.clear(); window.removeEventListener('heron-sidebar-confirm', handle) }
}
