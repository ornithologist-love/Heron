import type { ISessions } from '@deepseek-ai/dsh-api-session-controller/client'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { SidebarTab } from './state.ts'

export const SESSION_TAB_TYPE = 'workspace-conversation'

/** Resolve the gesture's own Session, and check live access again when it runs. */
export function createSessionTabRename(
  sessions: ISessions['list'],
  canRenameSession: (id: SessionId) => boolean,
  requestRename: (id: SessionId, currentTitle: string) => void,
) {
  function target(tab: SidebarTab) {
    if (tab.type !== SESSION_TAB_TYPE) return undefined
    const id = tab.id as SessionId
    const summary = sessions.getSnapshot().byId[id]
    if (summary === undefined || summary.blank || summary.origin === 'subagent' || !canRenameSession(id)) return undefined
    return { id, title: summary.title?.trim() ?? '' }
  }
  return {
    canRenameTab: (tab: SidebarTab) => target(tab) !== undefined,
    renameTab(tab: SidebarTab): void {
      const session = target(tab)
      if (session !== undefined) requestRename(session.id, session.title)
    },
  }
}
