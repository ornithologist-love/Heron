/**
 * Pinned Session cards above the Workspace sections (card layout only). Each
 * card shows the Session title, its update time, and the owning Workspace with
 * that Workspace's presentation icon; cards reorder by drag in a browser-local
 * order. Pinned Sessions leave their group rows while this list renders them.
 */
import { useState } from 'react'
import clsx from 'clsx'
import { IconFolderCloseRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import type { SessionListState } from '@deepseek-ai/dsh-api-session-controller/client'
import type { WorkspaceId } from '@deepseek-ai/dsh-api-workspace-controller/client'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { SessionStatusSnapshot } from '@deepseek-ai/dsh-client-ui-session/client'
import type { PropsRenderSlots } from '@deepseek-ai/dsh-client-ui-slots'
import type { WorkspaceBrowserProps } from '../contract/slots.ts'
import type { WorkspacePresentationIcon } from '../presentation.ts'
import { AgentBranch, SessionStatusDots, sessionStatuses, timeLabel } from './Rows.tsx'
import { sessionNode, type SessionNode } from '../tree.ts'
import css from './WorkspaceBrowser.module.css'

/** One pinned Session as the card list renders it. */
export interface PinnedCard {
  readonly id: SessionId
  readonly title: string
  readonly updatedAt: number
  /** Live run, child runs, unread completion and pending interaction, as Session rows show them. */
  readonly status: Pick<SessionNode, 'pendingInteraction' | 'running' | 'runningSubagentCount' | 'completed' | 'agents'>
  readonly workspaceTitle: string | undefined
  readonly workspaceIcon: WorkspacePresentationIcon | undefined
}

/**
 * Order pinned Sessions by the saved card order, then newest pin first.
 * @param pinnedSessionIds - registry-global pin set, newest pin first.
 * @param saved - browser-local card order.
 * @returns pinned ids in card order.
 */
export function pinnedCardOrder(pinnedSessionIds: readonly SessionId[], saved: readonly string[] | undefined): SessionId[] {
  const pinned = new Set<string>(pinnedSessionIds)
  const ordered = (saved ?? []).filter(id => pinned.has(id)) as SessionId[]
  const placed = new Set<string>(ordered)
  return [...pinnedSessionIds.filter(id => !placed.has(id)), ...ordered]
}

/**
 * Build the card models of pinned, non-archived Sessions with known summaries.
 * @param order - pinned ids in card order.
 * @param list - Session list snapshot.
 * @param archived - archive set.
 * @param workspaces - Workspace membership and display titles.
 * @param icons - presentation icon per Workspace id.
 * @param statuses - live Session statuses.
 * @returns the cards to render.
 */
export function pinnedCards(
  order: readonly SessionId[],
  list: SessionListState,
  archived: ReadonlySet<SessionId>,
  workspaces: readonly { readonly workspaceId: WorkspaceId; readonly title: string; readonly sessionIds: readonly SessionId[] }[],
  icons: ReadonlyMap<WorkspaceId, WorkspacePresentationIcon>,
  statuses: SessionStatusSnapshot,
): PinnedCard[] {
  const none = new Set<SessionId>()
  return order.flatMap((id) => {
    const summary = list.byId[id]
    if (summary === undefined || summary.blank || archived.has(id)) return []
    const workspace = workspaces.find(candidate => candidate.sessionIds.includes(id))
    return [{
      id,
      title: summary.title?.trim() ?? '',
      updatedAt: summary.updatedAt,
      status: sessionNode(summary, list, statuses, none, none),
      workspaceTitle: workspace?.title,
      workspaceIcon: workspace === undefined ? undefined : icons.get(workspace.workspaceId),
    }]
  })
}

/**
 * The pinned card list.
 * @param props.cards - cards in display order.
 * @param props.currentId - selected Session id.
 * @param props.onOpen - open one Session.
 * @param props.renderSlot - renders the Session row actions (pin, archive) on each card.
 * @param props.onReorder - save a new card order.
 * @param props.t - Workspace-browser translation seat.
 * @returns the section, or nothing when no card renders.
 */
export function PinnedSessions({
  cards, currentId, onOpen, renderSlot, renderFactorySlot, useContextMenu, useContextMenuTarget, onReorder, t,
}: {
  cards: readonly PinnedCard[]
  currentId: string | undefined
  onOpen: (id: SessionId) => void
  onReorder: (order: readonly SessionId[]) => void
  t: WorkspaceBrowserProps['t']
} & Pick<WorkspaceBrowserProps, 'renderFactorySlot' | 'useContextMenu' | 'useContextMenuTarget'>
  & PropsRenderSlots<'sidebar.workspaces.session.row.action' | 'sidebar.session.row.icon'>) {
  const [drag, setDrag] = useState<{ id: SessionId; over?: { id: SessionId; half: 'before' | 'after' } } | null>(null)
  const { getTriggerProps } = useContextMenu()
  const menuSessionId = useContextMenuTarget(target => target?.kind === 'session' ? target.value.sessionId : undefined)
  if (cards.length === 0) return null
  const now = Date.now()
  const commit = (): void => {
    const over = drag?.over
    setDrag(null)
    if (drag === null || over === undefined || over.id === drag.id) return
    const ids = cards.map(card => card.id).filter(id => id !== drag.id)
    const index = ids.indexOf(over.id)
    ids.splice(over.half === 'before' ? index : index + 1, 0, drag.id)
    onReorder(ids)
  }
  return (<>
    <section className={css.pinnedSection} aria-label={t('section.pinnedSessions')}>
      <div className={css.pinnedLabel}>{t('section.pinnedSessions')}</div>
      {cards.map((card) => {
        const marker = drag?.over?.id === card.id ? drag.over.half : undefined
        const target = { kind: 'session' as const, value: { sessionId: card.id, displayTitle: card.title } }
        const statuses = sessionStatuses(card.status, t)
        const primary = statuses[0]
        return (
          <AgentBranch key={card.id} agents={card.status.agents} currentId={currentId} selected={card.id === currentId} onOpen={onOpen} t={t}>
          {toggle => <div
            role="button"
            aria-selected={card.id === currentId}
            data-row-key={`pinned:${card.id}`}
            className={clsx(
              css.pinnedCard, menuSessionId === card.id && css.pinnedMenuOpen,
              marker === 'before' && css.pinnedDropBefore, marker === 'after' && css.pinnedDropAfter,
            )}
            onClick={() => { onOpen(card.id) }}
            {...getTriggerProps(target, { onKeyDown: (e) => {
              if (e.target !== e.currentTarget || (e.key !== 'Enter' && e.key !== ' ')) return
              e.preventDefault()
              onOpen(card.id)
            } })}
            draggable
            onDragStart={(e) => {
              e.dataTransfer.effectAllowed = 'move'
              e.dataTransfer.setData('text/plain', card.id)
              setDrag({ id: card.id })
            }}
            onDragOver={(e) => {
              if (drag === null) return
              e.preventDefault()
              const rect = e.currentTarget.getBoundingClientRect()
              const half = e.clientY < rect.top + rect.height / 2 ? 'before' : 'after'
              if (drag.over?.id !== card.id || drag.over.half !== half) setDrag({ ...drag, over: { id: card.id, half } })
            }}
            onDrop={(e) => { e.preventDefault(); commit() }}
            onDragEnd={() => { if (drag !== null) commit() }}
          >
            <span className={css.pinnedCardTop}>
              {primary.state !== 'idle' && <SessionStatusDots statuses={statuses} />}
              {renderSlot('sidebar.session.row.icon', { sessionId: card.id, size: 16 })}
              <span className={css.pinnedCardTitle}>{card.title || t('session.untitled')}</span>
              {toggle}
              <span className={css.pinnedCardTime}>{primary.trailingLabel ?? timeLabel(card.updatedAt, now, t)}</span>
            </span>
            {card.workspaceTitle !== undefined && (
              <span className={css.pinnedCardMeta}>
                <span className={css.pinnedCardIcon} aria-hidden="true">
                  {card.workspaceIcon !== undefined
                    ? <img src={card.workspaceIcon.src} alt="" />
                    : <IconFolderCloseRegular size={14} />}
                </span>
                <span>{card.workspaceTitle}</span>
              </span>
            )}
            <span className={css.pinnedCardUnpin} onClick={(e) => { e.stopPropagation() }}>
              {renderFactorySlot('contextMenu.button', {
                target,
                label: t('actions.session.aria', { name: card.title || t('session.untitled') }),
                className: css.pinnedCardMenuButton,
              })}
              {renderSlot('sidebar.workspaces.session.row.action', { sessionId: card.id, displayTitle: card.title })}
            </span>
          </div>}
          </AgentBranch>
        )
      })}
    </section>
    {/* Pinned cards sit inside the Workspace tree; this label restarts the
        Workspace list below them so the two groups read as separate sections. */}
    <div className={css.pinnedLabel}>{t('section.projects')}</div>
  </>)
}
