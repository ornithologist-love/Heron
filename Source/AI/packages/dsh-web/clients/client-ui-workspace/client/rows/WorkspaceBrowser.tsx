import { scheduleTitle, useSessionSchedules } from './sessionSchedules.ts'
/**
 * The workspace/session browsing region filling the sidebar shell's
 * `sidebar.workspaces` hole: section header (title + view options + add
 * workspace), search, the grouped tree or flat list, and the workspace
 * dialogs. Wide state renders the full browser; rail state renders the two
 * region icons (search / add workspace) as 36px controls on the shell's shared
 * rail entry path, each requesting expansion through the owner share. Adding
 * is the header button's one action, so it raises the directory flow with no
 * menu in between; the flow and its error dialog live in WorkspacePicker
 * (same package — direct composition, no slot between them). A Session row's
 * "..." menu and hover buttons are the `sidebar.workspaces.session.menu.item`
 * and `sidebar.workspaces.session.row.action` lists rendered through this
 * entry's `renderSlot`; the actions in them, this package's own included,
 * are slot entries with their own behavior, so this component threads no
 * action callbacks and hosts no action surface.
 */
import { type CSSProperties, type ReactNode, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import clsx from 'clsx'
import { WorkspaceDialogs } from './WorkspaceDialogs.tsx'
import {
  AnimatedRows, HoverCardGroup, IconArchiveCheckOutlineRegular, IconArchiveOffOutlineRegular, IconArchiveOutlineRegular,
  IconChevronsUpDownOutlineRegular, IconClockOutlineRegular, IconCloseFillRegular,
  IconFlatListOutlineRegular, IconFolderCloseRegular, IconProjectAddOutlineRegular,
  IconQueueOutlineRegular, IconSearchOutlineRegular, IconSlidersTwoOutlineRegular,
  IconWorkspaceTreeOutlineRegular, Menu, Tooltip,
} from '@deepseek-ai/dsh-client-ui-primitives'
import type {
  SessionListState, SessionSearchResultItem,
} from '@deepseek-ai/dsh-api-session-controller/client'
import type { WorkspaceId, WorkspaceView } from '@deepseek-ai/dsh-api-workspace-controller/client'
import { workspaceDisplayTitle } from '@deepseek-ai/dsh-api-workspace-controller/default-workspace'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { PropsRenderSlots } from '@deepseek-ai/dsh-client-ui-slots'
import type { WorkspaceBrowserProps } from '../contract/slots.ts'
import type { ExternalWorkspaceHostId, WorkspacePresentationSnapshot } from '../presentation.ts'
import type { ArchivedFilter, GroupNode, SessionNode, SessionOrderBy, SessionRowState } from '../tree.ts'
import {
  SESSION_WATERMARK_BASE, watermarkRows, requiredWatermark, type DragState, sessionDragOrder, moveWorkspace,
  deriveFlat, deriveGroups, deriveSearchResults, orderByRecency, owningGroupKey, workspaceParents, workspaceChildren,
  pinCurrentBlank, reconcileManualOrder, sessionMemberIds, UNGROUPED_KEY,
} from '../tree.ts'
import { desktopSidebar } from './desktop-sidebar.ts'
import { abbreviateHomePath } from '@deepseek-ai/dsh-util-workspace-path'
import { sessionStatuses as rowStatuses, hoverTimeLabel, createdLabel, displayTitle, timeLabel, LocalGlyph, ProjectRowItem, SearchResultItem, SessionNodeItem, type WorkspaceRowDecoration } from './Rows.tsx'
import { ExternalGroups } from './ExternalGroups.tsx'
import { PinnedSessions, pinnedCardOrder, pinnedCards } from './PinnedSessions.tsx'
import { MachineTitle } from './MachineTitle.tsx'
import { FLAT_SESSION_ORDER_KEY, type SessionGroupBy } from '../stores.ts'
import { WorkspacePickFlow } from '../WorkspacePicker.tsx'
import { RemoteWorkspacePicker } from '../RemoteWorkspacePicker.tsx'
import css from './WorkspaceBrowser.module.css'

/**
 * Column slide length (--ds-transition-duration-slow): rail-search focus waits it out —
 * focus() forces a synchronous layout and would jank the slide.
 */
const EXPAND_SLIDE_MS = 300
/** Pause between the latest keystroke and a Host content-search request. */
const SEARCH_DEBOUNCE_MS = 250
/** `session.search` wire bound, measured in JavaScript UTF-16 code units. */
const SEARCH_QUERY_MAX_CODE_UNITS = 500
/** Raise each listed group's watermark to its requirement; returns `marks` itself when nothing rises. */
function raiseWatermarks(
  marks: Readonly<Record<string, number>>,
  required: ReadonlyMap<string, number>,
): Readonly<Record<string, number>> {
  let raised = marks
  for (const [key, watermark] of required) {
    if (watermark > (raised[key] ?? SESSION_WATERMARK_BASE)) raised = { ...raised, [key]: watermark }
  }
  return raised
}

/** Keep controlled input and RPC payload inside the session.search wire contract. */
function sanitizeSearchQuery(value: string): string {
  const withoutNul = value.replaceAll('\0', '')
  if (withoutNul.length <= SEARCH_QUERY_MAX_CODE_UNITS) return withoutNul
  let end = SEARCH_QUERY_MAX_CODE_UNITS
  const last = withoutNul.charCodeAt(end - 1)
  const next = withoutNul.charCodeAt(end)
  if (last >= 0xD800 && last <= 0xDBFF && next >= 0xDC00 && next <= 0xDFFF) end--
  return withoutNul.slice(0, end)
}

/**
 * Accept the native drag at document level while a row drag is active: row
 * hover still owns the insertion marker, and releasing outside the list must
 * not be rendered as a rejected drop before dragend commits that last marker.
 */
function useNativeDragAcceptance(active: boolean): void {
  useEffect(() => {
    if (!active) return
    const acceptDrag = (event: DragEvent): void => {
      event.preventDefault()
      if (event.dataTransfer !== null) event.dataTransfer.dropEffect = 'move'
    }
    const acceptDrop = (event: DragEvent): void => { event.preventDefault() }
    document.addEventListener('dragover', acceptDrag)
    document.addEventListener('drop', acceptDrop)
    return () => {
      document.removeEventListener('dragover', acceptDrag)
      document.removeEventListener('drop', acceptDrop)
    }
  }, [active])
}

/** Grouping, ordering, and archived-filter menu; own open state so it resets with the wide chrome. */
function workspaceOptions({ groupBy, orderBy, archivedFilter, onGroupPick, onOrderPick, onArchivedFilterPick, t }: {
  groupBy: SessionGroupBy
  orderBy: SessionOrderBy
  archivedFilter: ArchivedFilter
  onGroupPick: (mode: SessionGroupBy) => void
  onOrderPick: (mode: SessionOrderBy) => void
  onArchivedFilterPick: (filter: ArchivedFilter) => void
  t: WorkspaceBrowserProps['t']
}) {
  return {
    items: [
      { type: 'label' as const, id: 'group-by', text: t('groupBy.label') },
      { id: 'workspace', label: t('groupBy.workspace'), icon: <IconFolderCloseRegular /> },
      { id: 'workspace-tree', label: t('groupBy.workspaceTree'), icon: <IconWorkspaceTreeOutlineRegular /> },
      { id: 'flat', label: t('groupBy.flat'), icon: <IconFlatListOutlineRegular /> },
      { type: 'separator' as const, id: 'order-by-separator' },
      { type: 'label' as const, id: 'order-by', text: t('orderBy.label') },
      { id: 'manual', label: t('orderBy.manual'), icon: <IconChevronsUpDownOutlineRegular /> },
      { id: 'updated', label: t('orderBy.updated'), icon: <IconClockOutlineRegular /> },
      { type: 'separator' as const, id: 'archived-filter-separator' },
      { type: 'label' as const, id: 'filter-by', text: t('filterBy.label') },
      { id: 'hide-archived', label: t('viewOptions.hideArchived'), icon: <IconArchiveOffOutlineRegular /> },
      { id: 'show-archived', label: t('viewOptions.showArchived'), icon: <IconQueueOutlineRegular /> },
      { id: 'only-archived', label: t('viewOptions.onlyArchived'), icon: <IconArchiveCheckOutlineRegular /> },
    ],
    selectedIds: [
      groupBy,
      orderBy,
      { default: 'hide-archived', show: 'show-archived', only: 'only-archived' }[archivedFilter],
    ],
    onSelect: (id: string) => {
      if (id === 'workspace' || id === 'workspace-tree' || id === 'flat') onGroupPick(id)
      else if (id === 'manual' || id === 'updated') onOrderPick(id)
      else if (id === 'hide-archived') onArchivedFilterPick('default')
      else if (id === 'show-archived') onArchivedFilterPick('show')
      else if (id === 'only-archived') onArchivedFilterPick('only')
    }
  }
}

function ViewOptionsMenu({ options, t }: { options: ReturnType<typeof workspaceOptions>; t: WorkspaceBrowserProps['t'] }) {
  const [open, setOpen] = useState(false)
  return (
    <Menu
      open={open}
      onClose={() => { setOpen(false) }}
      items={options.items}
      selectedIds={options.selectedIds}
      onSelect={id => { options.onSelect(id); setOpen(false) }}
      align="end"
      dense
      listClassName={css.viewOptionsMenu}
      // Portal: the section header clips overflow, so an in-place list would
      // be cut off at the header's bounds.
      portal
      anchor={(
        <Tooltip label={t('viewOptions.label')} side="bottom" delayMs={500} portal>
          <button
            type="button"
            className={clsx(css.iconButton, css.wide)}
            aria-label={t('viewOptions.label')}
            onClick={() => { setOpen(v => !v) }}
          >
            <IconSlidersTwoOutlineRegular />
          </button>
        </Tooltip>
      )}
    />
  )
}

/** In-flight Workspace-row drag: source identity plus the current marker. */
interface WorkspaceDragState {
  workspaceId: WorkspaceId
  over: { id: WorkspaceId; half: 'before' | 'after' } | null
}

/** Resolve an insertion side across the Workspace header, descendants, and Sessions. */
function workspaceGroupHalf(e: { clientY: number; currentTarget: HTMLElement }): 'before' | 'after' {
  const rect = e.currentTarget.getBoundingClientRect()
  return e.clientY < rect.top + rect.height / 2 ? 'before' : 'after'
}

type SessionTreeProps = Pick<
  WorkspaceBrowserProps,
  'useSessionStatus' | 'startSession' | 'open' | 'renderFactorySlot' | 'useContextMenuTarget' | 'useContextMenu'
  | 'insertWorkspaceBefore' | 't' | 'usePanelInfo'
  | 'useSessionAccess' | 'useWorkspaceAccess'
> & PropsRenderSlots<
  | 'sidebar.workspaces.session.row.action'
  | 'sidebar.session.row.trailing'
  | 'sidebar.session.row.leading'
  | 'sidebar.session.row.icon'
  | 'sidebar.session.row.hover'
> & {
  /** Deployment presentation: icons, the ungrouped heading and the Edit action. */
  presentation: WorkspacePresentationSnapshot
  /** Add a Workspace on one external machine; present when machine sections sit beside the local one. */
  onAddRemote?: ((hostId: ExternalWorkspaceHostId) => void) | undefined
  /** Hide the local machine's Workspace rows while keeping local Recent Sessions visible. */
  localExpanded?: boolean
  shortcuts: readonly import('@deepseek-ai/dsh-client-shortcuts/client').ShortcutCatalogEntry[]
  /** Always-mounted Session list snapshot. */
  list: SessionListState
  /** Host account home for POSIX hover-path abbreviation. */
  home?: string | undefined
  /** Workspaces in Host group order with browser-projected Session order. */
  workspaces: readonly WorkspaceView[]
  /** Browser-projected order for Sessions outside every Workspace. */
  ungroupedSessionIds: readonly SessionId[]
  /** Whether the current Workspace stream has a complete Host baseline. */
  workspaceReady: boolean
  /** Grouping, ordering, and filter changes replace the view without row motion. */
  animationResetKey: string
  /** Nest Workspaces under their nearest registered ancestors. */
  nestWorkspaces: boolean
  /** Explicit persisted group expansion, including descendants in tree mode. */
  groupExpansion: Readonly<Record<string, boolean>>
  /** Persist one Workspace group's expansion. */
  setGroupExpanded: (key: string, expanded: boolean) => void
  /** Save a drag order and select Manual. */
  setSessionOrder: (accountKey: string, order: readonly string[]) => void
  /** Registry-global pin and archive sets plus the archived-visibility choice. */
  rowState: SessionRowState
  /** Switch the archived filter back to the default hide-archived view. */
  onLeaveArchivedOnly: () => void
  /** Open the rename dialog from a row title double-click. */
  onSessionRenameRequest: (sessionId: SessionNode['id'], currentTitle: string) => void
  /** One Session chosen from search that must be exposed and scrolled into view. */
  revealSessionId?: SessionId | undefined
  /** Acknowledge that the chosen Session row has been revealed. */
  onSessionRevealed: (sessionId: SessionId) => void
  /** Card layout only: the pinned Session card section rendered above the groups. */
  pinnedSection?: ReactNode
}

/** The list-empty placeholder — a glyph over the text; the archived-only view names its filter and offers the way back. */
function EmptySessions({ rowState, onLeaveArchivedOnly, t }: Pick<SessionTreeProps, 'rowState' | 'onLeaveArchivedOnly' | 't'>) {
  const archivedOnly = rowState.archivedFilter === 'only'
  return (
    <div className={css.emptyState} data-row-key="empty">
      {archivedOnly ? <IconArchiveOutlineRegular size={24} /> : <IconQueueOutlineRegular size={24} />}
      <div>{archivedOnly ? t('empty.noneArchived') : t('empty.none')}</div>
      {archivedOnly && (
        <button type="button" className={css.emptyAction} onClick={onLeaveArchivedOnly}>
          {t('empty.viewOthers')}
        </button>
      )}
    </div>
  )
}

/**
 * Apply the presentation's row visibility to the Session list.
 * @param list - Session list snapshot.
 * @param presentation - excluded and classified Session ids.
 * @returns the list itself when nothing is hidden, otherwise a filtered copy.
 */
function visibleSessions(list: SessionListState, presentation: WorkspacePresentationSnapshot): SessionListState {
  const { excludedSessionIds, classifiedSessionIds } = presentation
  if ((excludedSessionIds === undefined || excludedSessionIds.length === 0) && classifiedSessionIds === undefined) return list
  const excluded = new Set(excludedSessionIds)
  const classified = classifiedSessionIds === undefined ? undefined : new Set(classifiedSessionIds)
  const visible = (id: string): boolean => !excluded.has(id) && (classified === undefined || classified.has(id))
  return {
    ...list,
    ids: list.ids.filter(visible),
    byId: Object.fromEntries(Object.entries(list.byId).filter(([id]) => visible(id))),
  }
}

/**
 * The pin and icon actions a local Workspace row offers under the deployment presentation.
 * @param presentation - current Workspace presentation.
 * @param workspaceId - the row's Workspace.
 * @param displayTitle - the row's display title.
 * @returns the row decoration; members are absent where the deployment offers no action.
 */
function localDecoration(
  presentation: WorkspacePresentationSnapshot, workspaceId: WorkspaceId, displayTitle: string,
): WorkspaceRowDecoration {
  const item = presentation.items.find(entry => entry.workspaceId === workspaceId)
  const target = { kind: 'local', workspaceId } as const
  const { setWorkspacePinned, editWorkspaceIcon } = presentation
  const pinned = item?.pinned === true
  return {
    pinned,
    togglePin: setWorkspacePinned === undefined || item?.pinLocked === true
      ? undefined : () => { setWorkspacePinned(target, !pinned) },
    editIcon: editWorkspaceIcon === undefined ? undefined : () => { editWorkspaceIcon(target, displayTitle) },
  }
}

/** The scrolling session tree; unmounting drops the sessions subscription and the session watermarks. */
function SessionTree({
  presentation, list, useSessionStatus, startSession, open, workspaces, ungroupedSessionIds,
  rowState, onLeaveArchivedOnly,
  workspaceReady, animationResetKey, usePanelInfo, useSessionAccess, useWorkspaceAccess,
  onSessionRenameRequest,
  renderSlot, renderFactorySlot, useContextMenuTarget, useContextMenu,
  insertWorkspaceBefore,
  nestWorkspaces, groupExpansion, setGroupExpanded,
  setSessionOrder, home, t, onAddRemote, localExpanded = true,
  revealSessionId, onSessionRevealed, shortcuts, pinnedSection,
}: SessionTreeProps) {
  const panelActive = usePanelInfo(info => info.activePanelId !== null)
  const statuses = useSessionStatus(s => s)
  const current = panelActive
    ? undefined
    : Object.values(list.byId).find(session => (session.retainedBy.mainView ?? 0) > 0)?.id
  const revealGroup = revealSessionId === undefined || !workspaceReady
    ? undefined
    : owningGroupKey(workspaces, revealSessionId)
  // Per-group raised watermarks; an absent key means the base watermark.
  const [storedWatermarks, setStoredWatermarks] = useState<Readonly<Record<string, number>>>({})
  // Advances on user-driven watermark changes so AnimatedRows settles them; automatic raises animate.
  const [watermarkMotionKey, setWatermarkMotionKey] = useState(0)
  // Transient drag marker state; the selected mode owns the resulting order.
  const [drag, setDrag] = useState<DragState | null>(null)
  const sessionDropCommitted = useRef(false)
  const [workspaceDrag, setWorkspaceDrag] = useState<WorkspaceDragState | null>(null)
  const workspaceDropCommitted = useRef(false)
  const nativeDragActive = drag !== null || workspaceDrag !== null
  useNativeDragAcceptance(nativeDragActive)
  const currentGroup = current === undefined || !workspaceReady
    ? undefined
    : owningGroupKey(workspaces, current)
  useEffect(() => {
    if (current === undefined || currentGroup === undefined || Object.hasOwn(groupExpansion, currentGroup)) return
    setGroupExpanded(currentGroup, true)
  }, [current, currentGroup, setGroupExpanded, groupExpansion])
  const parents = useMemo(() => workspaceParents(workspaces, nestWorkspaces), [nestWorkspaces, workspaces])
  const currentAncestors = useMemo(() => {
    const keys = new Set<string>()
    for (let key = currentGroup === undefined ? undefined : parents.get(currentGroup); key !== undefined; key = parents.get(key)) {
      keys.add(key)
    }
    return keys
  }, [currentGroup, parents])
  const recent = presentation.ungrouped === 'recent'
  const expandedGroups = useMemo(() => {
    const ancestorKeys = new Set<string | undefined>(parents.values())
    return [...workspaces.map(workspace => workspace.workspaceId), UNGROUPED_KEY]
      // The Recent heading cannot be collapsed, so its bucket stays expanded.
      .filter(key => (key === UNGROUPED_KEY && recent) || (groupExpansion[key] ?? ancestorKeys.has(key)))
  }, [groupExpansion, parents, workspaces, recent])
  const groups = useMemo(() => {
    const derived = deriveGroups(list, workspaces, rowState, statuses, {
      expandedGroups,
      ungroupedOrder: ungroupedSessionIds,
    })
    // Card layout lists pinned Sessions in the card section instead of their groups.
    if (presentation.layout !== 'cards') return derived
    return derived.map(group => ({
      ...group,
      sessions: group.sessions.filter(node => !node.pinned),
      sessionCount: group.sessionCount - group.sessions.filter(node => node.pinned).length,
    }))
  }, [list, workspaces, rowState, statuses, expandedGroups, ungroupedSessionIds, presentation.layout])
  useEffect(() => {
    for (let key = revealGroup; key !== undefined; key = parents.get(key)) {
      if (groupExpansion[key] === false || (key === revealGroup && groupExpansion[key] !== true)) {
        setGroupExpanded(key, true)
      }
    }
  }, [groupExpansion, parents, revealGroup, setGroupExpanded])
  const baselines = new Map(groups.map(group => [group.key, Math.max(SESSION_WATERMARK_BASE, requiredWatermark(
    group.sessions,
    current,
    group.key === revealGroup ? revealSessionId : undefined,
  ))]))
  const foldedKeys = new Set(groups.filter(group => !group.expanded).map(group => group.key))
  const underFoldedAncestor = (key: string): boolean => {
    for (let owner = parents.get(key); owner !== undefined; owner = parents.get(owner)) {
      if (foldedKeys.has(owner)) return true
    }
    return false
  }
  // A group hidden by a folded ancestor keeps its own expansion and rows but must not raise its watermark.
  const requiredWatermarks = new Map([...baselines].filter(([key]) => !underFoldedAncestor(key)))
  const sessionWatermarks = raiseWatermarks(storedWatermarks, requiredWatermarks)
  // Raising during render keeps the watermark monotonic without committing a lower frame first.
  if (sessionWatermarks !== storedWatermarks) setStoredWatermarks(marks => raiseWatermarks(marks, requiredWatermarks))
  const dropWatermarks = (drop: (key: string) => boolean): void => {
    if (!Object.keys(storedWatermarks).some(drop)) return
    setStoredWatermarks(marks => Object.fromEntries(Object.entries(marks).filter(([key]) => !drop(key))))
    setWatermarkMotionKey(key => key + 1)
  }
  const withinGroup = (key: string, root: string): boolean => {
    for (let owner: string | undefined = key; owner !== undefined; owner = parents.get(owner)) {
      if (owner === root) return true
    }
    return false
  }
  const now = Date.now()
  const commitSessionDrag = (activeDrag: DragState, over: NonNullable<DragState['over']>): void => {
    if (sessionDropCommitted.current) return
    sessionDropCommitted.current = true
    setDrag(null)
    const group = groups.find(candidate => candidate.key === activeDrag.accountKey)
    if (group === undefined) return
    if (over.id === activeDrag.sessionId) return
    const accountSessionIds = activeDrag.accountKey === UNGROUPED_KEY
      ? ungroupedSessionIds
      : workspaces.find(workspace => workspace.workspaceId === activeDrag.accountKey)?.sessionIds
    if (accountSessionIds === undefined) return
    const renderedSessions = watermarkRows(group.sessions, sessionWatermarks[group.key] ?? SESSION_WATERMARK_BASE).rows
    const nextOrder = sessionDragOrder(accountSessionIds, renderedSessions, activeDrag, over)
    if (nextOrder !== undefined) setSessionOrder(activeDrag.accountKey, nextOrder)
  }
  const commitWorkspaceDrag = (
    activeDrag: WorkspaceDragState,
    over: NonNullable<WorkspaceDragState['over']>,
  ): void => {
    if (workspaceDropCommitted.current) return
    workspaceDropCommitted.current = true
    setWorkspaceDrag(null)
    moveWorkspace(workspaces, parents, activeDrag.workspaceId, over, insertWorkspaceBefore)
  }
  const childrenByParent = useMemo(() => workspaceChildren(groups, parents), [groups, parents])
  const rootGroups = childrenByParent.get(undefined) ?? []
  const workspaceDropAtListStart = rootGroups[0]?.workspaceId !== undefined
    && workspaceDrag?.over?.id === rootGroups[0].workspaceId
    && workspaceDrag.over.half === 'before'

  const rowKeys: string[] = groups.length === 0 ? ['empty'] : []
  const renderGroup = (group: GroupNode, depth: number): ReactNode => {
    const workspaceId = group.workspaceId
    const children = childrenByParent.get(group.key) ?? []
    const compatibleDrag = workspaceDrag !== null && parents.get(workspaceDrag.workspaceId) === parents.get(group.key)
    const watermark = sessionWatermarks[group.key] ?? SESSION_WATERMARK_BASE
    const collapsed = watermarkRows(group.sessions, baselines.get(group.key) ?? SESSION_WATERMARK_BASE)
    const visible = watermarkRows(group.sessions, watermark)
    const sessionsExpanded = visible.hiddenCount === 0
    rowKeys.push(`workspace:${group.key}`)
    const childRows = group.expanded ? children.map(child => renderGroup(child, depth + 1)) : []
    const sessions = visible.rows
    for (const node of sessions) rowKeys.push(`session:${node.id}`)
    if (collapsed.hiddenCount > 0) rowKeys.push(`overflow:${group.key}`)
    const workspaceMarker = workspaceId !== undefined && workspaceDrag?.over?.id === workspaceId
      ? workspaceDrag.over.half
      : null
    const workspaceDragProps = workspaceId === undefined ? undefined : {
      start: () => {
        workspaceDropCommitted.current = false
        setWorkspaceDrag({ workspaceId, over: null })
      },
      end: () => {
        if (workspaceDrag?.over !== null && workspaceDrag?.over !== undefined) {
          commitWorkspaceDrag(workspaceDrag, workspaceDrag.over)
        } else {
          setWorkspaceDrag(null)
        }
        workspaceDropCommitted.current = false
      },
    }
    const hoverWorkspace = workspaceId === undefined || !compatibleDrag
      ? undefined
      : (half: 'before' | 'after') => {
        setWorkspaceDrag(active => active === null
          ? active
          : { ...active, over: { id: workspaceId, half } })
      }
    const dropWorkspace = workspaceId === undefined || !compatibleDrag
      ? undefined
      : (half: 'before' | 'after') => {
        commitWorkspaceDrag(workspaceDrag, { id: workspaceId, half })
      }
    return (
    // Group section: header, descendant Workspaces, and own Session rows. The
    // inter-group breathing room is the section's own margin
    // (WorkspaceBrowser.module.css).
      <div
        key={group.key}
        style={{ '--dsh-workspace-indent': `${depth * 12}px` } as CSSProperties}
        data-expanded={group.expanded && group.workspaceId !== undefined ? '' : undefined}
        className={clsx(
          css.groupSection,
          workspaceMarker === 'before' && css.workspaceDropBefore,
          workspaceMarker === 'after' && css.workspaceDropAfter,
        )}
        onDragOver={workspaceDrag === null
          ? undefined
          : (e) => {
            e.preventDefault()
            if (hoverWorkspace === undefined && parents.get(group.key) !== undefined) return
            e.stopPropagation()
            if (hoverWorkspace === undefined) {
              e.dataTransfer.dropEffect = 'none'
              if (workspaceDrag.over !== null) setWorkspaceDrag({ ...workspaceDrag, over: null })
            } else {
              e.dataTransfer.dropEffect = 'move'
              hoverWorkspace(workspaceGroupHalf(e))
            }
          }}
        onDrop={workspaceDrag === null
          ? undefined
          : (e) => {
            e.preventDefault()
            if (dropWorkspace === undefined && parents.get(group.key) !== undefined) return
            e.stopPropagation()
            if (dropWorkspace === undefined) {
              workspaceDropCommitted.current = true
              setWorkspaceDrag(null)
            } else {
              dropWorkspace(workspaceGroupHalf(e))
            }
          }}
      >
        <ProjectRowItem
          recent={recent && group.workspaceId === undefined}
          icon={presentation.items.find(item => item.workspaceId === group.workspaceId)?.icon}
          decoration={workspaceId === undefined ? undefined : localDecoration(presentation, workspaceId, group.label)}
          newShortcut={shortcuts.find(row => row.id === 'session.new')}
          group={group}
          renderFactorySlot={renderFactorySlot} useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget}
          useWorkspaceAccess={useWorkspaceAccess}
          containsCurrentDescendant={currentAncestors.has(group.key)}
          home={home}
          t={t}
          onToggle={() => {
            if (group.expanded) dropWatermarks(key => withinGroup(key, group.key))
            setGroupExpanded(group.key, !group.expanded)
          }}
          onCreate={(workspaceId) => {
            setGroupExpanded(group.key, true)
            startSession(workspaceId)
          }}
          drag={workspaceDragProps}
        />
        {childRows.length > 0 && (
          <div role="group">
            {childRows}
          </div>
        )}
        {sessions.map((node) => {
          // Session drag never leaves its browser-local account, and pinned
          // rows reorder only within their leading pinned block.
          const sameGroupDrag = drag !== null && drag.accountKey === group.key
          const compatibleTarget = sameGroupDrag && drag.pinned === node.pinned
          const normalizeHalf = (half: 'before' | 'after'): 'before' | 'after' =>
            node.blank ? 'after' : half
          const dragProps = {
            start: () => {
              sessionDropCommitted.current = false
              setDrag({ accountKey: group.key, sessionId: node.id, pinned: node.pinned, over: null })
            },
            active: compatibleTarget,
            marker: sameGroupDrag && drag.over?.id === node.id ? drag.over.half : null,
            hover: (half: 'before' | 'after') => {
            /* v8 ignore next -- narrowing guard: Rows gates hover on `active`, which is false while the drag state is null. */
              setDrag(d => (d === null ? d : {
                ...d, over: { id: node.id, half: normalizeHalf(half) },
              }))
            },
            drop: (half: 'before' | 'after') => {
            /* v8 ignore next -- narrowing guard: Rows gates drop on `active`, which is false while the drag state is null. */
              if (drag === null) return
              commitSessionDrag(drag, { id: node.id, half: normalizeHalf(half) })
            },
            end: () => {
              if (drag?.over !== null && drag?.over !== undefined) commitSessionDrag(drag, drag.over)
              else setDrag(null)
              sessionDropCommitted.current = false
            },
          }
          return (
            <SessionNodeItem
              key={node.id}
              flat={recent && group.workspaceId === undefined}
              node={node}
              currentId={current}
              now={now}
              onOpen={open}
              onRenameRequest={onSessionRenameRequest}
              renderSlot={renderSlot}
              renderFactorySlot={renderFactorySlot} useContextMenu={useContextMenu}
              useContextMenuTarget={useContextMenuTarget}
              onReveal={node.id === revealSessionId && group.key === revealGroup
                ? () => { onSessionRevealed(node.id) }
                : undefined}
              drag={dragProps}
              home={home}
              useSessionAccess={useSessionAccess}
              t={t}
            />
          )
        })}
        {collapsed.hiddenCount > 0 && (
          <button
            type="button"
            className={css.sessionOverflowButton}
            data-row-key={`overflow:${group.key}`}
            aria-expanded={sessionsExpanded}
            onClick={() => {
              if (sessionsExpanded) {
                dropWatermarks(key => key === group.key)
                return
              }
              setStoredWatermarks(marks => ({
                ...marks,
                [group.key]: visible.hiddenCount <= SESSION_WATERMARK_BASE ? Infinity : watermark + SESSION_WATERMARK_BASE,
              }))
              setWatermarkMotionKey(key => key + 1)
            }}
          >
            {sessionsExpanded
              ? t('sessions.collapse')
              : t('sessions.expand', { n: visible.hiddenCount })}
          </button>
        )}
      </div>
    )
  }

  const groupRows = localExpanded ? rootGroups.filter(group => group.workspaceId !== undefined).map(group => renderGroup(group, 0)) : []
  const looseRows = rootGroups.filter(group => group.workspaceId === undefined).map(group => renderGroup(group, 0))
  return (
    <HoverCardGroup className={clsx(css.treeBody, css.wide, presentation.layout === 'cards' && css.cards)}>
      {pinnedSection}
      {workspaceDropAtListStart && <span className={css.listTopDropIndicator} aria-hidden="true" />}
      <AnimatedRows
        className={clsx(css.list, workspaceDropAtListStart && css.listTopDropActive)}
        role="tree"
        label={t('section.sessions')}
        rowKeys={rowKeys}
        ready={list.phase === 'ready' && workspaceReady && !nativeDragActive}
        resetKey={JSON.stringify([animationResetKey, watermarkMotionKey, localExpanded])}
      >
        {localExpanded && groups.length === 0 && (
          <EmptySessions rowState={rowState} onLeaveArchivedOnly={onLeaveArchivedOnly} t={t} />
        )}
        {groupRows}
        <ExternalGroups catalog={presentation.external} decorations={presentation.externalItems}
          setPinned={presentation.setWorkspacePinned} editIcon={presentation.editWorkspaceIcon} active={panelActive} recent={recent}
          archivedFilter={rowState.archivedFilter} onAdd={onAddRemote}
          machineExpansion={presentation.machineExpansion} t={t}
          useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget} />
        {/* Local Recent Sessions remain separate from the machine sections. */}
        {onAddRemote !== undefined && looseRows.length > 0 ? <div className={css.sharedSection}>{looseRows}</div> : looseRows}
      </AnimatedRows>
    </HoverCardGroup>
  )
}

/** The flat "In one list" body: every session is one draggable top-level row. */
function FlatList({
  list, sessionIds, rowState, onLeaveArchivedOnly, useSessionStatus, useSessionAccess, open, onSessionRenameRequest,
  usePanelInfo, setSessionOrder, workspaceReady, animationResetKey,
  revealSessionId, onSessionRevealed, renderSlot, renderFactorySlot, useContextMenuTarget, useContextMenu, home, t, external, onAddRemote,
  localExpanded = true, machineExpansion,
}: Pick<
  SessionTreeProps,
  | 'useSessionStatus'
  | 'useSessionAccess'
  | 'open'
  | 'onSessionRenameRequest'
  | 'renderSlot'
  | 'renderFactorySlot' | 'useContextMenuTarget' | 'useContextMenu'
  | 'usePanelInfo'
  | 'setSessionOrder'
  | 'workspaceReady'
  | 'animationResetKey'
  | 'revealSessionId'
  | 'onSessionRevealed'
  | 'rowState'
  | 'onLeaveArchivedOnly'
  | 'home'
  | 't'
> & {
  list: SessionListState
  sessionIds: readonly SessionId[]
  external: WorkspacePresentationSnapshot['external']
  onAddRemote?: SessionTreeProps['onAddRemote']
  localExpanded?: boolean
  machineExpansion?: WorkspacePresentationSnapshot['machineExpansion']
}) {
  const panelActive = usePanelInfo(info => info.activePanelId !== null)
  const statuses = useSessionStatus(s => s)
  const rows = useMemo(
    () => deriveFlat(list, sessionIds, rowState, statuses),
    [list, sessionIds, rowState, statuses],
  )
  const [drag, setDrag] = useState<DragState | null>(null)
  const dropCommitted = useRef(false)
  useNativeDragAcceptance(drag !== null)
  const currentId = panelActive
    ? undefined
    : Object.values(list.byId).find(session => (session.retainedBy.mainView ?? 0) > 0)?.id
  const commitDrag = (activeDrag: DragState, over: NonNullable<DragState['over']>): void => {
    if (dropCommitted.current) return
    dropCommitted.current = true
    setDrag(null)
    const nextOrder = sessionDragOrder(sessionIds, rows, activeDrag, over)
    if (nextOrder !== undefined) setSessionOrder(FLAT_SESSION_ORDER_KEY, nextOrder)
  }
  const now = Date.now()
  return (
    <HoverCardGroup className={clsx(css.treeBody, css.wide)}>
      <AnimatedRows
        className={clsx(css.list, css.flatList)}
        role="tree"
        label={t('section.sessions')}
        rowKeys={!localExpanded ? [] : rows.length === 0 ? ['empty'] : rows.map(row => `session:${row.id}`)}
        ready={list.phase === 'ready' && workspaceReady && drag === null}
        resetKey={`${animationResetKey}/${String(localExpanded)}`}
      >
        {localExpanded && rows.length === 0 && (
          <EmptySessions rowState={rowState} onLeaveArchivedOnly={onLeaveArchivedOnly} t={t} />
        )}
        {localExpanded && rows.map((node) => {
          const active = drag !== null && drag.pinned === node.pinned
          const normalizeHalf = (half: 'before' | 'after'): 'before' | 'after' =>
            node.blank ? 'after' : half
          return (
            <SessionNodeItem
              key={node.id}
              node={node}
              currentId={currentId}
              now={now}
              onOpen={open}
              onRenameRequest={onSessionRenameRequest}
              renderSlot={renderSlot}
              renderFactorySlot={renderFactorySlot} useContextMenu={useContextMenu}
              useContextMenuTarget={useContextMenuTarget}
              onReveal={node.id === revealSessionId
                ? () => { onSessionRevealed(node.id) }
                : undefined}
              useSessionAccess={useSessionAccess}
              drag={{
                start: () => {
                  dropCommitted.current = false
                  setDrag({ accountKey: FLAT_SESSION_ORDER_KEY, sessionId: node.id, pinned: node.pinned, over: null })
                },
                active,
                marker: active && drag.over?.id === node.id ? drag.over.half : null,
                hover: (half) => {
                  setDrag(current => current === null ? current : {
                    ...current, over: { id: node.id, half: normalizeHalf(half) },
                  })
                },
                drop: (half) => {
                  if (drag !== null) commitDrag(drag, { id: node.id, half: normalizeHalf(half) })
                },
                end: () => {
                  if (drag?.over !== null && drag?.over !== undefined) commitDrag(drag, drag.over)
                  else setDrag(null)
                  dropCommitted.current = false
                },
              }}
              home={home}
              t={t}
            />
          )
        })}
        <ExternalGroups catalog={external} active={panelActive} onAdd={onAddRemote} machineExpansion={machineExpansion} t={t}
          archivedFilter={rowState.archivedFilter}
          useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget} />
      </AnimatedRows>
    </HoverCardGroup>
  )
}

interface RemoteSearchState {
  query: string
  status: 'idle' | 'loading' | 'ready' | 'error'
  items: readonly SessionSearchResultItem[]
  hasMore: boolean
}

function useHistorySearch(normalizedQuery: string, searchSessions: WorkspaceBrowserProps['searchSessions']) {
  const [remoteSearch, setRemoteSearch] = useState<RemoteSearchState>({
    query: '',
    status: 'idle',
    items: [],
    hasMore: false,
  })
  useEffect(() => {
    if (normalizedQuery === '') {
      setRemoteSearch({ query: '', status: 'idle', items: [], hasMore: false })
      return
    }
    const controller = new AbortController()
    setRemoteSearch({
      query: normalizedQuery,
      status: 'loading',
      items: [],
      hasMore: false,
    })
    const timer = window.setTimeout(() => {
      searchSessions(normalizedQuery, controller.signal).then((result) => {
        if (controller.signal.aborted) return
        setRemoteSearch({
          query: normalizedQuery,
          status: 'ready',
          items: result.items,
          hasMore: result.hasMore,
        })
      }).catch(() => {
        if (controller.signal.aborted) return
        setRemoteSearch({
          query: normalizedQuery,
          status: 'error',
          items: [],
          hasMore: false,
        })
      })
    }, SEARCH_DEBOUNCE_MS)
    return () => {
      window.clearTimeout(timer)
      controller.abort()
    }
  }, [normalizedQuery, searchSessions])
  return remoteSearch
}

/** Flat search body: local metadata matches plus the current Host result page. */
function SearchResults({
  useSessions,
  useSessionStatus,
  open,
  onUnarchive,
  workspaces,
  archivedSessionIds,
  archivedFilter,
  query,
  remote,
  resultLimit,
  usePanelInfo,
  useSessionAccess,
  useContextMenu,
  useContextMenuTarget,
  t, external, onAddRemote, machineExpansion,
}: Pick<WorkspaceBrowserProps, 'useSessions' | 'useSessionStatus' | 'open' | 't' | 'usePanelInfo' | 'useSessionAccess'
  | 'useContextMenu' | 'useContextMenuTarget'> & {
    workspaces: readonly WorkspaceView[]
    archivedSessionIds: readonly SessionNode['id'][]
    /** Search matches follow the archived filter selected for the list. */
    archivedFilter: ArchivedFilter
    /** Unarchive an archived result row in place. */
    onUnarchive: (id: SessionNode['id']) => void
    query: string
    remote: RemoteSearchState
    resultLimit: number
    external: WorkspacePresentationSnapshot['external']
    /** Present when each machine section owns its own search, so this query stays local. */
    onAddRemote?: SessionTreeProps['onAddRemote']
    machineExpansion?: WorkspacePresentationSnapshot['machineExpansion']
  }) {
  const panelActive = usePanelInfo(info => info.activePanelId !== null)
  const list = useSessions(s => s)
  const statuses = useSessionStatus(s => s)
  const currentRemote = remote.query === query
    ? remote
    : { query, status: 'loading' as const, items: [], hasMore: false }
  const results = useMemo(
    () => deriveSearchResults(
      list,
      workspaces,
      query,
      archivedSessionIds,
      archivedFilter,
      statuses,
      currentRemote,
      resultLimit,
    ),
    [list, workspaces, query, archivedSessionIds, archivedFilter, statuses, currentRemote, resultLimit],
  )
  const pending = currentRemote.status === 'loading'
  const currentId = panelActive
    ? undefined
    : Object.values(list.byId).find(session => (session.retainedBy.mainView ?? 0) > 0)?.id

  return (
    <div className={clsx(css.treeBody, css.wide)}>
      <div className={css.list}>
        <div className={css.searchTree} role="tree" aria-label={t('search.results.aria')}>
          {results.items.map(result => (
            <SearchResultItem
              key={result.id}
              result={result}
              currentId={currentId}
              onOpen={open}
              onUnarchive={onUnarchive}
              useSessionAccess={useSessionAccess}
              t={t}
            />
          ))}
        </div>
        {pending && (
          /* Two skeleton rows on an empty list, one when local matches already
             show and only the content hits are outstanding. */
          <div role="status" aria-label={t('search.pending')}>
            {(results.items.length === 0 ? [0, 1] : [0]).map(i => (
              <div key={i} className={css.skeletonRow} aria-hidden="true">
                <span className={css.skeletonDot} />
                <span className={css.skeletonBars}>
                  <span className={css.skeletonBar} />
                  <span className={clsx(css.skeletonBar, css.skeletonBarWide)} />
                </span>
              </div>
            ))}
          </div>
        )}
        {!pending && results.items.length === 0 && (
          <div className={css.empty}>{t('search.noMatches')}</div>
        )}
        {results.hasMore && (
          <div className={css.searchStatus}>
            {t('search.hasMore', { n: resultLimit })}
          </div>
        )}
      </div>
      <ExternalGroups catalog={external} active={panelActive} query={onAddRemote === undefined ? query : ''}
        archivedFilter={archivedFilter} onAdd={onAddRemote} machineExpansion={machineExpansion} t={t}
        useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget} />
    </div>
  )
}

/**
 * Render the browsing region.
 * @param props - composed slot props (shell owner share + store + injected actions).
 * @returns the region element tree.
 */
export function WorkspaceBrowser({
  wide,
  usePanelInfo,
  expandSidebar, connectors,
  useSectionScroller,
  useSessions,
  useSessionStatus,
  useSessionAccess,
  useWorkspaceAccess,
  useWorkspaces,
  useStore,
  actions,
  startSession,
  open,
  requestSessionRename,
  notifyArchivedNotOpenable,
  renameWorkspace, useWorkspaceActionRequest, settleWorkspaceAction,
  deleteWorkspace,
  insertWorkspaceBefore,
  unarchiveSession,
  createWorkspace,
  searchSessions,
  searchResultLimit,
  useDirectoryFlow,
  useHostInfo,
  useShortcuts,
  useWorkspaceShortcuts,
  useWorkspacePresentation,
  requestSearch,
  renameSession, canRenameWorkspace, sessionTools, canReorderWorkspace, canStartSession, requestAddWorkspace,
  closeAddWorkspace,
  setDirectoryBusy,
  renderSlot, renderFactorySlot, useContextMenuTarget, useContextMenu,
  t,
}: WorkspaceBrowserProps) {
  const home = useHostInfo(info => info.home)
  const shortcuts = useShortcuts(rows => rows)
  const searchShortcut = shortcuts.find(row => row.id === 'session.search')
  const addShortcut = shortcuts.find(row => row.id === 'workspace.add')
  const shortcutState = useWorkspaceShortcuts(state => state)
  // Ordering remains live while the rail or search replaces the list body.
  const presentation = useWorkspacePresentation(state => state)
  const allSessions = useSessions(state => state)
  const list = useMemo(() => visibleSessions(allSessions, presentation), [allSessions, presentation])
  const registeredWorkspaces = useWorkspaces(state => state.items)
  const storedWorkspaces = useMemo(() => {
    const pinned = new Set(presentation.items.filter(item => item.pinned === true).map(item => item.workspaceId))
    if (pinned.size === 0) return registeredWorkspaces
    return [
      ...registeredWorkspaces.filter(item => pinned.has(item.workspaceId)),
      ...registeredWorkspaces.filter(item => !pinned.has(item.workspaceId)),
    ]
  }, [registeredWorkspaces, presentation.items])
  // The resolved name, not `t`, is the memo dependency: the bound seat keeps
  // its identity across a language switch.
  const defaultWorkspaceName = t('workspace.defaultName')
  const workspaces = useMemo(
    () => storedWorkspaces.map(workspace => ({
      ...workspace,
      title: workspaceDisplayTitle(workspace.title, defaultWorkspaceName),
    })),
    [storedWorkspaces, defaultWorkspaceName],
  )
  const workspacePhase = useWorkspaces(state => state.phase)
  const workspaceStreamState = useWorkspaces(state => state.state)
  const archivedSessionIds = useWorkspaces(state => state.archivedSessionIds)
  const pinnedSessionIds = useWorkspaces(state => state.pinnedSessionIds)
  // Live occupancy of this surface's directory-flow hole (the same source the
  // flow reads): a composition without a picking affordance can add nothing.
  const directoryFlowAvailable = useDirectoryFlow(occupied => occupied)
  const groupBy = useStore(s => s.groupBy)
  const orderBy = useStore(s => s.orderBy)
  // Persisted view blobs written before the archived filter existed rehydrate
  // without the field; they read as the default hide-archived view.
  const archivedFilter = useStore(s => s.archivedFilter ?? 'default')
  const groupExpansion = useStore(s => s.groupExpansion)
  const sessionOrderByAccount = useStore(s => s.sessionOrderByAccount)
  // Archived sessions are not openable: the row stays visible under the
  // filter but a click explains instead of navigating.
  const guardedOpen = (sessionId: SessionId): void => {
    if (archivedSessionIds.includes(sessionId)) {
      notifyArchivedNotOpenable()
      return
    }
    open(sessionId)
  }
  const leaveArchivedOnly = (): void => { actions.setArchivedFilter('default') }
  const workspaceReady = workspacePhase === 'ready' && workspaceStreamState !== 'loading'
  const mainSessionId = Object.values(list.byId)
    .find(session => (session.retainedBy.mainView ?? 0) > 0)?.id
  const currentBlank = mainSessionId !== undefined && list.byId[mainSessionId]?.blank === true
    ? mainSessionId
    : undefined
  const ungroupedMemberIds = useMemo(() => {
    const accounted = new Set(workspaces.flatMap(workspace => workspace.sessionIds))
    return list.ids.filter(id => list.byId[id] !== undefined && !accounted.has(id))
  }, [list, workspaces])
  const orderState = useMemo(
    () => ({ pinnedSessionIds, archivedSessionIds }),
    [archivedSessionIds, pinnedSessionIds],
  )
  const rowState = useMemo<SessionRowState>(
    () => ({ ...orderState, archivedFilter }),
    [orderState, archivedFilter],
  )
  const flatMemberIds = useMemo(() => sessionMemberIds(list), [list])
  const orderedWorkspaces = useMemo(() => workspaces.map((workspace) => {
    const memberIds = workspace.sessionIds
    const baseOrder = orderBy === 'updated'
      ? orderByRecency(memberIds, list.byId)
      : reconcileManualOrder(memberIds, sessionOrderByAccount[workspace.workspaceId], list.byId, orderState)
    return {
      ...workspace,
      sessionIds: pinCurrentBlank(
        baseOrder,
        currentBlank !== undefined && memberIds.includes(currentBlank) ? currentBlank : undefined,
      ),
    }
  }), [currentBlank, list.byId, orderBy, orderState, sessionOrderByAccount, workspaces])
  const orderedUngroupedSessionIds = useMemo(() => {
    const baseOrder = orderBy === 'updated'
      ? orderByRecency(ungroupedMemberIds, list.byId)
      : reconcileManualOrder(ungroupedMemberIds, sessionOrderByAccount[UNGROUPED_KEY], list.byId, orderState)
    return pinCurrentBlank(
      baseOrder,
      currentBlank !== undefined && ungroupedMemberIds.includes(currentBlank) ? currentBlank : undefined,
    )
  }, [currentBlank, list.byId, orderBy, orderState, sessionOrderByAccount, ungroupedMemberIds])
  const orderedFlatSessionIds = useMemo(() => {
    const baseOrder = orderBy === 'updated'
      ? orderByRecency(flatMemberIds, list.byId)
      : reconcileManualOrder(flatMemberIds, sessionOrderByAccount[FLAT_SESSION_ORDER_KEY], list.byId, orderState)
    return pinCurrentBlank(
      baseOrder,
      currentBlank !== undefined && flatMemberIds.includes(currentBlank) ? currentBlank : undefined,
    )
  }, [currentBlank, flatMemberIds, list.byId, orderBy, orderState, sessionOrderByAccount])
  const activeSessionOrders = useMemo<Readonly<Record<string, readonly SessionId[]>>>(() => Object.fromEntries([
    ...orderedWorkspaces.map(workspace => [workspace.workspaceId, workspace.sessionIds] as const),
    [UNGROUPED_KEY, orderedUngroupedSessionIds] as const,
    [FLAT_SESSION_ORDER_KEY, orderedFlatSessionIds] as const,
  ]), [orderedFlatSessionIds, orderedUngroupedSessionIds, orderedWorkspaces])
  useEffect(() => {
    if (workspacePhase !== 'ready') return
    actions.retainAccountKeys([
      UNGROUPED_KEY,
      FLAT_SESSION_ORDER_KEY,
      ...workspaces.map(workspace => workspace.workspaceId),
    ])
  }, [actions.retainAccountKeys, workspacePhase, workspaces])
  useEffect(() => {
    if (list.phase !== 'ready' || workspaceReady || orderBy !== 'manual' || currentBlank === undefined) return
    // A first prompt can end blank pinning before the Workspace baseline arrives.
    // Preserve saved members until that baseline can establish departures.
    const changed: Record<string, readonly string[]> = {}
    for (const [key, ids] of Object.entries(activeSessionOrders)) {
      if (key !== FLAT_SESSION_ORDER_KEY && workspacePhase !== 'ready') continue
      const saved = sessionOrderByAccount[key] ?? []
      if (ids[0] !== currentBlank || saved[0] === currentBlank) continue
      changed[key] = [currentBlank, ...saved.filter(id => id !== currentBlank)]
    }
    if (Object.keys(changed).length > 0) actions.syncSessionOrders(changed)
  }, [
    actions.syncSessionOrders,
    activeSessionOrders,
    currentBlank,
    list.phase,
    orderBy,
    sessionOrderByAccount,
    workspacePhase,
    workspaceReady,
  ])
  useEffect(() => {
    if (list.phase !== 'ready' || !workspaceReady || orderBy !== 'manual' || currentBlank === undefined) return
    const moved = Object.entries(activeSessionOrders).some(([key, ids]) =>
      ids[0] === currentBlank && sessionOrderByAccount[key]?.[0] !== currentBlank)
    if (moved) actions.syncSessionOrders(activeSessionOrders)
  }, [
    actions.syncSessionOrders,
    activeSessionOrders,
    currentBlank,
    list.phase,
    orderBy,
    sessionOrderByAccount,
    workspaceReady,
  ])
  const saveSessionOrder = (accountKey: string, order: readonly string[]): void => {
    actions.setSessionOrder(accountKey, order, activeSessionOrders)
  }
  const pinnedOrder = useStore(s => s.pinnedOrder)
  const sessionStatuses = useSessionStatus(s => s)
  const cards = useMemo(() => {
    if (presentation.layout !== 'cards') return []
    const icons = new Map(presentation.items.flatMap(item => item.icon === undefined ? [] : [[item.workspaceId, item.icon] as const]))
    return pinnedCards(pinnedCardOrder(pinnedSessionIds, pinnedOrder), list, new Set(archivedSessionIds), workspaces, icons,
      sessionStatuses)
  }, [presentation.layout, presentation.items, pinnedSessionIds, pinnedOrder, list, archivedSessionIds, workspaces, sessionStatuses])
  // The query outlives the tree and the input (both wide-only) so collapsing
  // does not silently drop an in-progress filter.
  const [query, setQuery] = useState('')
  const [searchExpanded, setSearchExpanded] = useState(false)
  const [searchSpacingMotionEnabled, setSearchSpacingMotionEnabled] = useState(false)
  const [searchOnExpand, setSearchOnExpand] = useState(false)
  const [lastSearchRequest, setLastSearchRequest] = useState(0)
  // Search state must commit before the effect expands the shell's external store.
  if (lastSearchRequest !== shortcutState.searchRequest) {
    setLastSearchRequest(shortcutState.searchRequest)
    if (shortcutState.searchRequest !== 0) {
      setSearchExpanded(true)
      setSearchSpacingMotionEnabled(wide)
      if (!wide) setSearchOnExpand(true)
    }
  }
  // Search gestures animate spacing; entering wide layout from the rail lands at its final geometry.
  if (!wide && searchSpacingMotionEnabled) setSearchSpacingMotionEnabled(false)
  const changeSearchExpanded = (expanded: boolean): void => {
    setSearchSpacingMotionEnabled(wide)
    setSearchExpanded(expanded)
  }
  const [revealSessionId, setRevealSessionId] = useState<SessionId | undefined>(undefined)
  const normalizedQuery = sanitizeSearchQuery(query).trim()
  const remoteSearch = useHistorySearch(normalizedQuery, searchSessions)
  const [desktopQuery, setDesktopQuery] = useState('')
  const desktopHistory = useHistorySearch(desktopQuery, searchSessions)
  useEffect(() => {
    if (globalThis.location?.hash !== '#heron-ai-view=hosted') return
    const search = (event: Event) => setDesktopQuery(sanitizeSearchQuery((event as CustomEvent<string>).detail).trim())
    window.addEventListener('heron-sidebar-search', search)
    return () => window.removeEventListener('heron-sidebar-search', search)
  }, [])
  const searchRoot = useRef<HTMLDivElement | null>(null)
  const searchInput = useRef<HTMLInputElement | null>(null)
  // The list area is this section's own vertical scroller; the sidebar hands wheel
  // scrolling over its viewport to it once the navigation has moved away.
  const { bindScrollerRef } = useSectionScroller()
  const focusSearch = useCallback(() => {
    searchInput.current?.focus({ preventScroll: true })
  }, [])
  // Section-header ＋ opens the picker menu (same popover in wide and rail
  // states; the menu anchors on this button).
  const wsPickerOpen = shortcutState.addRequested
  const wsPlusRef = useRef<HTMLButtonElement>(null)
  const workspaceActionRequest = useWorkspaceActionRequest(value => value)

  const openSearchResult = (sessionId: SessionId): void => {
    if (archivedSessionIds.includes(sessionId)) {
      notifyArchivedNotOpenable()
      return
    }
    setRevealSessionId(sessionId)
    setQuery('')
    changeSearchExpanded(false)
    open(sessionId)
  }
  const acknowledgeSessionReveal = (sessionId: SessionId): void => {
    setRevealSessionId(current => current === sessionId ? undefined : current)
  }
  useEffect(() => {
    if (normalizedQuery !== '') setRevealSessionId(undefined)
  }, [normalizedQuery])

  // Rail search = expand + land in the search box: the flag arms before the
  // expand request; once the shell flips wide the input mounts and takes focus.
  useEffect(() => {
    if (wide && searchOnExpand) {
      const timer = window.setTimeout(() => {
        focusSearch()
        setSearchOnExpand(false)
      }, EXPAND_SLIDE_MS)
      return () => { window.clearTimeout(timer) }
    }
  }, [wide, searchOnExpand, focusSearch])
  useEffect(() => {
    if (shortcutState.searchRequest === 0) return
    closeAddWorkspace()
    if (!wide || searchInput.current?.closest('[inert]')) {
      setSearchOnExpand(true)
      expandSidebar()
    } else focusSearch()
  }, [shortcutState.searchRequest, focusSearch])

  useEffect(() => {
    if (!wide || !searchExpanded || searchOnExpand) return
    focusSearch()
  }, [wide, searchExpanded, searchOnExpand, focusSearch])

  // Outside-click dismissal stays off while the rail gesture is in flight
  // (searchOnExpand): the rail click flips the shell wide and mounts this
  // listener during its own dispatch, then keeps bubbling to document with
  // the now-unmounted rail button as its target — outside searchRoot, so the
  // listener would dismiss the search that click just opened.
  useEffect(() => {
    if (!wide || !searchExpanded || searchOnExpand) return
    const onClick = (event: MouseEvent): void => {
      if (!(event.target instanceof Node) || searchRoot.current?.contains(event.target) === true) return
      searchInput.current?.blur()
      if (normalizedQuery !== '') return
      changeSearchExpanded(false)
    }
    document.addEventListener('click', onClick)
    return () => { document.removeEventListener('click', onClick) }
  }, [normalizedQuery, wide, searchExpanded, searchOnExpand])



  // The search results' restore button; the row actions own the rest of the
  // Session verbs as slot entries.
  const onSessionUnarchive = (sessionId: SessionNode['id']) => {
    unarchiveSession(sessionId).catch((reason: unknown) => {
      console.warn('session unarchive rejected:', reason)
    })
  }
  const [remoteAddHost, setRemoteAddHost] = useState<ExternalWorkspaceHostId>()

  // Beside external machines, this header becomes the local machine's section: search and
  // add act on this machine only, and the view options move to a row above every machine.
  const machines = wide && !!presentation.external?.hosts.length && !presentation.external.hideLocalWorkspaces
  const localExpanded = !machines || searchExpanded || normalizedQuery !== '' || presentation.machineExpansion?.local !== false
  const activePanel = usePanelInfo(info => info.activePanelId)
  const panelActive = activePanel !== null
  const options = useMemo(() => workspaceOptions({
    groupBy, orderBy, archivedFilter, t, onGroupPick: actions.setGroupBy,
    onOrderPick: mode => actions.setOrderBy(mode, activeSessionOrders),
    onArchivedFilterPick: actions.setArchivedFilter,
  }), [groupBy, orderBy, archivedFilter, t, actions, activeSessionOrders])
  const schedules = useSessionSchedules()
  const [desktopReveal, setDesktopReveal] = useState<SessionNode['id']>()
  const [desktopLimits, setDesktopLimits] = useState<Record<string, number>>({})
  const lastDesktopRows = useRef('')
  useEffect(() => {
    if (globalThis.location?.hash !== '#heron-ai-view=hosted' || !workspaceReady || list.phase !== 'ready') return
    const now = Date.now()
    const sessions = new Map<string, SessionNode>()
    const statusFields = (node: Pick<SessionNode, 'id' | 'pendingInteraction' | 'running' | 'runningSubagentCount' | 'completed' | 'archived'>) => {
      if (node.archived) return {}
      const statuses = rowStatuses(node, t)
      const primary = statuses[0]
      if (primary.state === 'idle') {
        const title = scheduleTitle(schedules?.[node.id])
        return title ? { status: 'scheduled', statusTitle: title } : {}
      }
      return { status: primary.state, statusTitle: statuses.map(s => s.label).join(' · '),
        ...(primary.trailingLabel ? { time: primary.trailingLabel } : {}) }
    }
    const folders = new Map<string, GroupNode>()
    const { rows, groups, accounts, parents, overflow } = desktopSidebar({
      reveal: desktopReveal, limits: desktopLimits, flatKey: FLAT_SESSION_ORDER_KEY,
      searchActions: item => {
        return { ...statusFields(item),
          archiveTitle: item.archived && sessionTools(item.id, false, true).archive ? t('actions.unarchive') : undefined }
      },
      sessionActions: node => {
        sessions.set(node.id, node)
        const tools = sessionTools(node.id, node.pinned, node.archived)
        return {
          ...statusFields(node),
          hoverPath: node.cwd && abbreviateHomePath(node.cwd, home),
          hoverTime: hoverTimeLabel(node.updatedAt, now, t),
          hoverState: [...rowStatuses(node, t)
            .filter(status => !node.archived || (status.state !== 'idle' && status.state !== 'done'))
            .map(status => status.label), ...(!node.archived && schedules?.[node.id] ? [scheduleTitle(schedules[node.id])] : []), ...(node.archived ? [t('row.archived')] : [])].join(' · '),
          pinTitle: tools.pin && t(node.pinned ? 'actions.unpin' : 'actions.pin'),
          pinned: node.pinned, archiveTitle: tools.archive && t(node.archived ? 'actions.unarchive' : 'actions.archive'),
          moreTitle: t('actions.session.aria', { name: displayTitle(node, t) }),
          renamable: tools.rename, draggable: tools.reorder,
        }
      },
      workspaceActions: group => {
        const id = group.workspaceId
        if (!id) return {}
        folders.set(group.key, group)
        const decoration = localDecoration(presentation, id, group.label)
        return {
          hoverPath: group.cwd && abbreviateHomePath(group.cwd, home),
          hoverTime: group.createdAt === undefined ? undefined : createdLabel(group.createdAt, t),
          pinTitle: decoration.togglePin && t(decoration.pinned ? 'actions.unpinWorkspace' : 'actions.pinWorkspace'),
          iconTitle: decoration.editIcon && t('actions.workspaceIcon'),
          moreTitle: t('actions.workspace.aria', { name: group.label }),
          draggable: canReorderWorkspace(id),
        }
      },
      list, orderedWorkspaces, orderedFlatSessionIds, orderedUngroupedSessionIds, rowState, sessionStatuses,
      canStartSession, nestWorkspaces: groupBy === 'workspace-tree',
      toolbar: {
        connectorsTitle: connectors?.label, connectorsActive: activePanel === 'connectors',
        viewTitle: t('viewOptions.label'), addTitle: directoryFlowAvailable ? t('workspace.add') : undefined,
        options: options.items.map(item => ({ id: item.id, label: item.label ?? item.text,
          type: item.type, selected: options.selectedIds.some(id => id === item.id) })),
      },
      query: desktopQuery, history: desktopHistory, limit: searchResultLimit,
      presentation, cards, groupExpansion, selected: panelActive ? undefined : mainSessionId, flat: groupBy === 'flat',
      t, title: node => displayTitle(node, t), time: at => timeLabel(at, now, t),
    })
    if (desktopReveal && !desktopQuery) {
      setDesktopReveal(undefined)
      const key = owningGroupKey(orderedWorkspaces, desktopReveal)
      const members = accounts.get(key)
      if (members && members.length > SESSION_WATERMARK_BASE) {
        setDesktopLimits(marks => ({ ...marks, [key]: Math.max(marks[key] ?? 0, members.length) }))
      }
    }
    const payload = JSON.stringify({ event: 'heron-ai-sidebar', rows })
    if (payload !== lastDesktopRows.current) {
      Reflect.get(window, 'chrome')?.webview?.postMessage(payload)
      lastDesktopRows.current = payload
    }
    const toggle = (event: Event) => {
      const id = (event as CustomEvent<string>).detail
      if (groups.has(id)) {
        if (groups.get(id)) setDesktopLimits(marks => {
          const next = { ...marks }
          for (const key of Object.keys(next)) {
            for (let owner: string | undefined = key; owner !== undefined; owner = parents.get(owner)) {
              if (owner === id) { delete next[key]; break }
            }
          }
          return next
        })
        actions.setGroupExpanded(id, !groups.get(id))
      }
    }
    const rename = (event: Event) => {
      const detail = (event as CustomEvent).detail
      const { kind, id, title } = detail
      const workspace = registeredWorkspaces.find(item => item.workspaceId === id)
      const session = list.byId[id]
      const folder = kind === 'workspace'
      if (folder ? !workspace || !canRenameWorkspace(workspace.workspaceId) || presentation.editWorkspace
        : !session || session.blank || !sessionTools(session.id, false, false).rename) return
      if (title === undefined) {
        detail.result = {
          caption: t(folder ? 'rename.workspace.title' : 'rename.session.title'),
          field: t(folder ? 'field.workspaceName' : 'field.sessionName'),
          cancel: t('cancel'), confirm: t('rename'),
          initial: folder ? folders.get(id)?.label ?? workspace?.title : session?.title ?? '',
          stored: folder ? workspace?.title : undefined,
          conflicts: folder ? workspaces.filter(item => item.workspaceId !== id)
            .map(item => ({ name: item.title, error: t('conflict.named', { name: item.title }) })) : [],
        }
      } else if (title.trim()) {
        detail.result = folder ? renameWorkspace(id, title.trim()) : renameSession(id, title.trim())
      } else return
      event.preventDefault()
    }
    window.addEventListener('heron-sidebar-rename', rename)
    const command = (event: Event) => {
      const { action, value } = (event as CustomEvent).detail
      if (action === 'sidebar-open') {
        if (!value.searchResult || archivedSessionIds.includes(value.id)) guardedOpen(value.id)
        else {
          const owner = owningGroupKey(orderedWorkspaces, value.id)
          for (let key: string | undefined = owner; key !== undefined; key = parents.get(key)) actions.setGroupExpanded(key, true)
          setDesktopReveal(value.id)
          open(value.id)
        }
      }
      if (action === 'sidebar-overflow' && overflow.has(value))
        setDesktopLimits(marks => ({ ...marks, [value]: overflow.get(value)! }))
      if (action === 'sidebar-drop') {
        const { kind, id, target, half } = value
        if (half !== 'before' && half !== 'after') return
        if (kind === 'workspace') {
          const source = folders.get(id)?.workspaceId
          const dest = folders.get(target)?.workspaceId
          if (source && dest && canReorderWorkspace(source))
            moveWorkspace(orderedWorkspaces, parents, source, { id: dest, half }, insertWorkspaceBefore)
          return
        }
        const node = sessions.get(id)
        if (!node || !sessionTools(node.id, node.pinned, node.archived).reorder) return
        for (const [accountKey, members] of accounts) {
          if (!members.includes(node)) continue
          const pinnedCards = accountKey === null
          const order = pinnedCards ? members.map(row => row.id) : activeSessionOrders[accountKey]
          if (!order) return
          const next = sessionDragOrder(order, members,
            { accountKey: accountKey ?? '', sessionId: node.id, pinned: node.pinned, over: null }, { id: target, half })
          if (next) {
            if (accountKey === null) actions.setPinnedOrder(next)
            else saveSessionOrder(accountKey, next)
          }
          return
        }
      }
      if (action === 'sidebar-row') {
        const { id, kind, tool } = value
        const node = sessions.get(id)
        const folder = folders.get(id)
        if (kind === 'session' && node) {
          const tools = sessionTools(node.id, node.pinned, node.archived)
          if (tool === 'pin') tools.pin?.()
        } else if (kind === 'workspace' && folder?.workspaceId) {
          const decoration = localDecoration(presentation, folder.workspaceId, folder.label)
          if (tool === 'pin') decoration.togglePin?.()
        }
      }
      if (action === 'sidebar-view') options.onSelect(value)
      if (action === 'sidebar-connectors') connectors?.open()
      if (action === 'sidebar-add' && directoryFlowAvailable) requestAddWorkspace()
      if (action === 'sidebar-create' && groups.has(value) && canStartSession(value)) {
        actions.setGroupExpanded(value, true)
        startSession(value)
      }
    }
    window.addEventListener('heron-sidebar-command', command)
    window.addEventListener('heron-toggle-workspace', toggle)
    return () => {
      window.removeEventListener('heron-toggle-workspace', toggle)
      window.removeEventListener('heron-sidebar-rename', rename)
      window.removeEventListener('heron-sidebar-command', command)
    }
  }, [workspaceReady, list, mainSessionId, panelActive, activePanel, connectors, groupBy, orderedFlatSessionIds, orderedWorkspaces,
    orderedUngroupedSessionIds, rowState, sessionStatuses, presentation, groupExpansion, archivedFilter, cards, actions, t, desktopQuery, desktopHistory, searchResultLimit, options, directoryFlowAvailable, requestAddWorkspace, canStartSession, startSession, sessionTools, canReorderWorkspace, workspaces, registeredWorkspaces, renameSession, renameWorkspace, canRenameWorkspace, desktopReveal, home, archivedSessionIds, open, notifyArchivedNotOpenable, schedules, desktopLimits, activeSessionOrders, insertWorkspaceBefore])
  const viewOptions = <ViewOptionsMenu options={options} t={t} />
  const onAddRemote = machines ? setRemoteAddHost : undefined

  return (
    <div className={clsx(css.root, !wide && css.rail)}>
      {machines && (
        <div className={css.sectionHeader}>
          <span className={clsx(css.sectionLabel, css.wide, css.globalLabel)}>
            {groupBy === 'flat' ? t('section.sessions') : t('section.workspaces')}
          </span>
          <div className={css.headerActions}>{viewOptions}</div>
        </div>
      )}
      <div className={clsx(machines ? css.machineHeader : css.sectionHeader,
        wide && searchSpacingMotionEnabled && css.searchSpacingMotion)} data-sidebar-workspace-header="">
        {machines
          ? <MachineTitle name={t('section.localWorkspaces')} icon={<LocalGlyph size={16} />} hidden={searchExpanded} t={t}
            toggle={presentation.machineExpansion && { expanded: localExpanded,
              onClick: () => {
                setQuery('')
                setSearchExpanded(false)
                presentation.machineExpansion?.setExpanded(undefined, !localExpanded)
              } }} />
          : wide && (
            <span className={clsx(css.sectionLabel, css.wide, searchExpanded && css.sectionLabelHidden)}>
              {groupBy === 'flat' ? t('section.sessions') : t('section.workspaces')}
            </span>
          )}
        {wide && (
          <div className={clsx(css.searchSlot, searchExpanded && css.searchSlotExpanded)}>
            <div
              ref={searchRoot}
              className={clsx(css.search, searchExpanded && css.searchExpanded)}
              onClick={() => {
                closeAddWorkspace()
                changeSearchExpanded(true)
                focusSearch()
              }}
            >
              <Tooltip label={t('search')} shortcutKeys={searchShortcut?.keys} side="bottom" delayMs={500} disabled={searchExpanded} portal>
                <button
                  type="button"
                  className={css.searchButton}
                  aria-label={t('search.sessions.aria')}
                  aria-keyshortcuts={searchShortcut?.aria}
                  aria-expanded={searchExpanded}
                  onClick={() => {
                    requestSearch()
                  }}
                >
                  <IconSearchOutlineRegular size={searchExpanded ? 11 : 14} />
                </button>
              </Tooltip>
              <input
                ref={searchInput}
                className={css.searchInput}
                type="text"
                placeholder={t('search.placeholder')}
                maxLength={SEARCH_QUERY_MAX_CODE_UNITS}
                value={query}
                tabIndex={searchExpanded ? 0 : -1}
                onChange={(e) => { setQuery(sanitizeSearchQuery(e.target.value)) }}
                onKeyDown={(e) => {
                  if (e.key !== 'Escape') return
                  setQuery('')
                  changeSearchExpanded(false)
                }}
              />
              {searchExpanded && (
                <button
                  type="button"
                  className={css.clearButton}
                  aria-label={t('search.clear')}
                  onClick={(e) => {
                    e.stopPropagation()
                    setQuery('')
                    changeSearchExpanded(false)
                  }}
                >
                  <IconCloseFillRegular />
                </button>
              )}
            </div>
          </div>
        )}
        <div className={clsx(css.headerActions, wide && searchExpanded && css.headerActionsHidden)}>
          {wide && !presentation.external?.hideLocalWorkspaces && !machines && viewOptions}
          {/* Adding is the button's one action, so a composition with no
              picking affordance has nothing to offer here: the region hides the
              button rather than leaving a dead one in the header. */}
          {directoryFlowAvailable && (
            <Tooltip label={t('workspace.add')} shortcutKeys={addShortcut?.keys} side="bottom" delayMs={500} portal>
              <button
                ref={wsPlusRef}
                type="button"
                className={css.iconButton}
                aria-label={t('workspace.add')}
                aria-keyshortcuts={addShortcut?.aria}
                onClick={() => {
                  requestAddWorkspace()
                }}
              >
                <IconProjectAddOutlineRegular size={wide ? 16 : 18} />
              </button>
            </Tooltip>
          )}
        </div>
        {/* Add flow + its error dialog (same package — direct composition). */}
        <WorkspacePickFlow
          t={t}
          open={wsPickerOpen}
          anchorRef={wsPlusRef}
          useWorkspaces={useWorkspaces}
          renderFactorySlot={renderFactorySlot}
          presentationItems={presentation.items}
          external={machines ? undefined : presentation.external}
          createWorkspace={createWorkspace}
          useDirectoryFlow={useDirectoryFlow}
          renderDirectoryFlow={owner => renderSlot('sidebar.workspaces.directoryFlow', owner)}
          addOnly
          onBusyChange={setDirectoryBusy}
          side="right"
          onPick={(workspaceId) => {
            closeAddWorkspace()
            startSession(workspaceId, { clearPreviousDraft: false })
          }}
          onClose={() => { closeAddWorkspace() }}
        />
        {remoteAddHost !== undefined && presentation.external && <RemoteWorkspacePicker catalog={presentation.external}
          hostId={remoteAddHost} renderFactorySlot={renderFactorySlot} t={t}
          onLocal={() => { setRemoteAddHost(undefined) }} onClose={() => { setRemoteAddHost(undefined) }} />}
      </div>

      {/* The collapsed rail keeps search as its own 36px control. */}
      {!wide && <div className={css.search}>
        <Tooltip label={t('search')} shortcutKeys={searchShortcut?.keys} portal>
          <button
            type="button"
            className={css.searchButton}
            aria-label={t('search.sessions.aria')}
            aria-keyshortcuts={searchShortcut?.aria}
            onClick={() => {
              requestSearch()
            }}
          >
            <IconSearchOutlineRegular size={18} />
          </button>
        </Tooltip>
      </div>}

      {/* Always-mounted seat keeps the region's flex slot while the list
          itself is wide-only. */}
      <div ref={wide ? bindScrollerRef : undefined} className={css.listArea} data-sidebar-list-area="">
        {wide && (presentation.external?.hideLocalWorkspaces
          ? <ExternalGroups catalog={presentation.external} decorations={presentation.externalItems}
            setPinned={presentation.setWorkspacePinned} editIcon={presentation.editWorkspaceIcon} active={true} query={normalizedQuery}
            machineExpansion={presentation.machineExpansion} recent={presentation.ungrouped === 'recent'} t={t}
            useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget} />
          : normalizedQuery !== ''
            ? (
              <SearchResults
                external={presentation.external}
                onAddRemote={onAddRemote}
                machineExpansion={presentation.machineExpansion}
                useContextMenu={useContextMenu}
                useContextMenuTarget={useContextMenuTarget}
                usePanelInfo={usePanelInfo}
                useSessionAccess={useSessionAccess}
                useSessions={useSessions}
                useSessionStatus={useSessionStatus}
                open={openSearchResult}
                onUnarchive={onSessionUnarchive}
                workspaces={workspaces}
                archivedSessionIds={archivedSessionIds}
                archivedFilter={archivedFilter}
                query={normalizedQuery}
                remote={remoteSearch}
                resultLimit={searchResultLimit}
                t={t}
              />
            )
            : groupBy === 'flat'
              ? (
                <FlatList
                  useSessionAccess={useSessionAccess}
                  external={presentation.external}
                  machineExpansion={presentation.machineExpansion}
                  localExpanded={localExpanded}
                  onAddRemote={onAddRemote}
                  usePanelInfo={usePanelInfo}
                  list={list}
                  sessionIds={orderedFlatSessionIds}
                  rowState={rowState}
                  onLeaveArchivedOnly={leaveArchivedOnly}
                  workspaceReady={workspaceReady}
                  animationResetKey={`${groupBy}/${orderBy}/${archivedFilter}`}
                  useSessionStatus={useSessionStatus}
                  open={guardedOpen}
                  onSessionRenameRequest={requestSessionRename}
                  renderSlot={renderSlot}
                  renderFactorySlot={renderFactorySlot} useContextMenu={useContextMenu}
                  useContextMenuTarget={useContextMenuTarget}
                  setSessionOrder={saveSessionOrder}
                  revealSessionId={revealSessionId}
                  onSessionRevealed={acknowledgeSessionReveal}
                  home={home}
                  t={t}
                />
              )
              : (
                <SessionTree
                  useSessionAccess={useSessionAccess}
                  useWorkspaceAccess={useWorkspaceAccess}
                  presentation={presentation}
                  localExpanded={localExpanded}
                  onAddRemote={onAddRemote}
                  usePanelInfo={usePanelInfo}
                  list={list}
                  shortcuts={shortcuts}
                  useSessionStatus={useSessionStatus}
                  onSessionRenameRequest={requestSessionRename}
                  renderSlot={renderSlot}
                  renderFactorySlot={renderFactorySlot} useContextMenu={useContextMenu}
                  useContextMenuTarget={useContextMenuTarget}
                  workspaces={orderedWorkspaces}
                  ungroupedSessionIds={orderedUngroupedSessionIds}
                  workspaceReady={workspaceReady}
                  nestWorkspaces={groupBy === 'workspace-tree'}
                  animationResetKey={`${groupBy}/${orderBy}/${archivedFilter}`}
                  groupExpansion={groupExpansion}
                  setGroupExpanded={actions.setGroupExpanded}
                  setSessionOrder={saveSessionOrder}
                  rowState={rowState}
                  onLeaveArchivedOnly={leaveArchivedOnly}
                  startSession={startSession}
                  open={guardedOpen}
                  insertWorkspaceBefore={insertWorkspaceBefore}
                  revealSessionId={revealSessionId}
                  onSessionRevealed={acknowledgeSessionReveal}
                  pinnedSection={presentation.layout === 'cards'
                    ? <PinnedSessions cards={cards} currentId={mainSessionId} onOpen={guardedOpen}
                      renderSlot={renderSlot} renderFactorySlot={renderFactorySlot}
                      useContextMenu={useContextMenu} useContextMenuTarget={useContextMenuTarget}
                      onReorder={actions.setPinnedOrder} t={t} />
                    : undefined}
                  home={home}
                  t={t}
                />
              ))}
      </div>

      {workspaceActionRequest !== null && <WorkspaceDialogs key={`${workspaceActionRequest.action}/${workspaceActionRequest.workspaceId}`}
        request={workspaceActionRequest} workspaces={workspaces} renameWorkspace={renameWorkspace} deleteWorkspace={deleteWorkspace}
        settleWorkspaceAction={settleWorkspaceAction} t={t} />}
    </div>
  )
}
