import type { WorkspaceBrowserProps } from '../contract/slots.ts'
import type { WorkspacePresentationSnapshot } from '../presentation.ts'
import type { PinnedCard } from './PinnedSessions.tsx'
import { SESSION_WATERMARK_BASE, requiredWatermark, watermarkRows, workspaceParents, workspaceChildren, deriveSearchResults, deriveFlat, deriveGroups, owningGroupKey, UNGROUPED_KEY, type SessionNode } from '../tree.ts'

type Tree = Parameters<typeof deriveGroups>

// Keep the native host on the same ordered, filtered workspace projection as the Web sidebar.
export function desktopSidebar({
  list, orderedWorkspaces, orderedFlatSessionIds, orderedUngroupedSessionIds, rowState, sessionStatuses,
  reveal, searchActions, limits = {}, flatKey, sessionActions, workspaceActions, canStartSession, toolbar, nestWorkspaces = false, query, history, limit, presentation, cards, groupExpansion, selected, flat, t, title, time,
}: {
  reveal?: SessionNode['id'] | undefined
  searchActions?: (node: ReturnType<typeof deriveSearchResults>['items'][number]) => object
  limits?: Record<string, number>
  flatKey: string
  sessionActions?: (node: SessionNode) => object
  workspaceActions?: (group: ReturnType<typeof deriveGroups>[number]) => object
  canStartSession: WorkspaceBrowserProps['canStartSession']
  toolbar: object
  nestWorkspaces?: boolean
  query: string
  history: Parameters<typeof deriveSearchResults>[6] & { query: string; status: string }
  limit: number
  list: Tree[0]
  orderedWorkspaces: Tree[1]
  orderedFlatSessionIds: Parameters<typeof deriveFlat>[1]
  orderedUngroupedSessionIds: readonly string[]
  rowState: Tree[2]
  sessionStatuses: Tree[3]
  presentation: WorkspacePresentationSnapshot
  cards: readonly PinnedCard[]
  groupExpansion: Readonly<Record<string, boolean>>
  selected: SessionNode['id'] | undefined
  flat: boolean
  t: WorkspaceBrowserProps['t']
  title: (node: SessionNode) => string
  time: (updatedAt: number) => string
}) {
  const rows: object[] = []
  const heading = (title: string) => rows.push({ kind: 'heading', title })
  const session = (node: SessionNode, nested = false, depth = 0, detail?: string, account?: string) => {
    const row = list.byId[node.id]
    const model = list.projectionsBySession?.[node.id]?.values?.modelSelection ?? row?.projectionValues?.modelSelection
    const route = row?.running ? model?.lastUsed ?? model?.next : model?.next ?? model?.lastUsed
    rows.push({ kind: 'session', id: node.id, title: title(node), nested, depth, detail, account, reveal: node.id === reveal,
      selected: selected === node.id, archived: node.archived, icon: route?.provider,
      time: node.blank ? '' : time(node.updatedAt), ...(!node.blank && sessionActions?.(node)) })
  }
  const empty = () => {
    const archived = rowState.archivedFilter === 'only'
    rows.push({ kind: 'empty', archived, title: t(archived ? 'empty.noneArchived' : 'empty.none') })
    if (archived) rows.push({ kind: 'leave-archived', title: t('empty.viewOthers') })
  }
  const parents = workspaceParents(orderedWorkspaces, nestWorkspaces)
  const accounts = new Map<string | null, readonly SessionNode[]>()
  const overflow = new Map<string, number>()
  const groups = new Map<string, boolean>()
  if (!presentation.external?.hideLocalWorkspaces) {
    if (query) {
      const current = history.query === query ? history : { items: [], hasMore: false, status: 'loading' }
      const results = deriveSearchResults(list, orderedWorkspaces, query, rowState.archivedSessionIds,
        rowState.archivedFilter, sessionStatuses, current, limit)
      for (const item of results.items) rows.push({ kind: 'session', id: item.id,
        ...searchActions?.(item), searchResult: true, title: item.title || t('session.untitled'), detail: item.workspace || t('group.ungrouped'), snippet: item.snippet,
        selected: item.id === selected, archived: item.archived })
      if (current.status === 'loading') heading(t('search.pending'))
      else if (!results.items.length) heading(t('search.noMatches'))
      if (results.hasMore) heading(t('search.hasMore', { n: limit }))
      return { rows, groups, accounts, parents, overflow }
    }
    rows.push({ kind: 'heading', searchable: true, ...toolbar, title: flat ? t('section.sessions') : t('section.workspaces') })
    if (flat) {
      const nodes = deriveFlat(list, orderedFlatSessionIds, rowState, sessionStatuses)
      if (!nodes.length) empty()
      accounts.set(flatKey, nodes)
      for (const node of nodes) session(node)
    } else {
      const recent = presentation.ungrouped === 'recent'
      const current = selected && owningGroupKey(orderedWorkspaces, selected)
      const ancestors = new Set(parents.values())
      const keys = [...orderedWorkspaces.map(item => item.workspaceId), UNGROUPED_KEY]
      const expandedGroups = keys.filter(key => (key === UNGROUPED_KEY && recent) || (groupExpansion[key] ?? (key === current || ancestors.has(key))))
      const tree = deriveGroups(list, orderedWorkspaces, rowState, sessionStatuses,
        { expandedGroups, ungroupedOrder: orderedUngroupedSessionIds })
      const pinned = presentation.layout === 'cards' && rowState.archivedFilter !== 'only'
      if (pinned && cards.length) {
        heading(t('section.pinnedSessions'))
        const pinnedRows = cards.map(card => ({
          ...card.status, id: card.id, title: card.title, updatedAt: card.updatedAt,
          pinned: true, blank: false, archived: false,
        }))
        accounts.set(null, pinnedRows)
        pinnedRows.forEach((node, i) => session(node, false, 0, cards[i]?.workspaceTitle))
        heading(t('section.projects'))
      }
      if (!tree.length) empty()
      const decorations = new Map(presentation.items.map(item => [item.workspaceId, item]))
      const children = workspaceChildren(tree, parents)
      function render(group: (typeof tree)[number], depth: number) {
        if (group.workspaceId === undefined && recent) heading(t('group.recent'))
        else {
          groups.set(group.key, group.expanded)
          const item = group.workspaceId === undefined ? undefined : decorations.get(group.workspaceId)
          rows.push({ kind: 'workspace', id: group.key, depth, account: parents.get(group.key),
            ...workspaceActions?.(group), createTitle: group.workspaceId && canStartSession(group.workspaceId) ? t('actions.newSession') : undefined, expanded: group.expanded,
            title: group.workspaceId === undefined ? t('group.ungrouped') : group.label,
            pinned: item?.pinned, icon: item?.icon?.src })
        }
        if (group.expanded) for (const child of children.get(group.key) ?? []) render(child, depth + 1)
        const members = pinned ? group.sessions.filter(node => !node.pinned) : group.sessions
        const base = Math.max(SESSION_WATERMARK_BASE, requiredWatermark(members, selected, reveal))
        const mark = Math.max(base, limits[group.key] ?? 0)
        const visible = watermarkRows(members, mark)
        accounts.set(group.key, visible.rows)
        for (const node of visible.rows) session(node, true, depth, undefined, group.key)
        if (watermarkRows(members, base).hiddenCount > 0) {
          const n = visible.hiddenCount
          overflow.set(group.key, n === 0 ? 0 : n <= SESSION_WATERMARK_BASE ? Infinity : mark + SESSION_WATERMARK_BASE)
          rows.push({ kind: 'overflow', id: group.key, depth, nested: true,
            title: n ? t('sessions.expand', { n }) : t('sessions.collapse') })
        }
      }
      for (const root of children.get(undefined) ?? []) render(root, 0)
    }
  }
  return { rows, groups, accounts, parents, overflow }
}
