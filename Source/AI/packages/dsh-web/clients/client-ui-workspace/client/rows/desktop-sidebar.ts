import type { WorkspaceBrowserProps } from '../contract/slots.ts'
import type { WorkspacePresentationSnapshot } from '../presentation.ts'
import type { PinnedCard } from './PinnedSessions.tsx'
import { workspaceParents, workspaceLabel, deriveFlat, deriveGroups, UNGROUPED_KEY, type SessionNode } from '../tree.ts'

type Tree = Parameters<typeof deriveGroups>

// Keep the native host on the same ordered, filtered workspace projection as the Web sidebar.
export function desktopCatalog({
  list, orderedWorkspaces, orderedFlatSessionIds, orderedUngroupedSessionIds, rowState, sessionStatuses,
  flatKey, sessionActions, workspaceActions, canStartSession, toolbar, nestWorkspaces = false, limit, presentation, cards, groupExpansion, selected, flat, t, title, time,
}: {
  flatKey: string
  sessionActions?: (node: SessionNode) => object
  workspaceActions?: (group: ReturnType<typeof deriveGroups>[number]) => object
  canStartSession: WorkspaceBrowserProps['canStartSession']
  toolbar: object
  nestWorkspaces?: boolean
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
  const selection = selected === undefined ? undefined : list.byId[selected]
  const selectedAgent = selection?.origin === 'subagent' ? selected : undefined
  const selectedParent = selectedAgent ? selection?.parentId : selected
  const session = (node: SessionNode) => {
    const row = list.byId[node.id]
    const model = list.projectionsBySession?.[node.id]?.values?.modelSelection ?? row?.projectionValues?.modelSelection
    const route = row?.running ? model?.lastUsed ?? model?.next : model?.next ?? model?.lastUsed
    return {
      row: { kind: 'session', id: node.id, title: title(node), selected: selectedParent === node.id, archived: node.archived,
        icon: route?.provider, time: node.blank ? '' : time(node.updatedAt), ...(!node.blank && sessionActions?.(node)) },
      blank: !!node.blank, title: node.title, updatedAt: node.updatedAt, workspace: workspaceLabel(node.cwd),
      ...(node.agents ? { agents: node.agents } : {}),
      attention: !!(node.running || node.runningSubagentCount || node.pendingInteraction || node.completed),
    }
  }
  const parents = workspaceParents(orderedWorkspaces, nestWorkspaces)
  const accounts = new Map<string | null, readonly SessionNode[]>()
  const groups = new Set<string>()
  const recent = presentation.ungrouped === 'recent'
  const tree = deriveGroups(list, orderedWorkspaces, rowState, sessionStatuses, {
    expandedGroups: [...orderedWorkspaces.map(w => w.workspaceId), UNGROUPED_KEY], ungroupedOrder: orderedUngroupedSessionIds,
  })
  const decorations = new Map(presentation.items.map(item => [item.workspaceId, item]))
  const nodes = deriveFlat(list, orderedFlatSessionIds, rowState, sessionStatuses)
  const pinned = !flat && presentation.layout === 'cards' && rowState.archivedFilter !== 'only'
  const visibleCards = pinned ? cards.map(c => ({ id: c.id, title: c.title, workspace: c.workspaceTitle })) : []
  const byId = new Map(nodes.map(node => [node.id, node]))
  if (flat) accounts.set(flatKey, nodes)
  else accounts.set(null, visibleCards.flatMap(c => byId.get(c.id) ?? []))
  const folders = tree.map(group => {
    const id = group.key
    const item = group.workspaceId === undefined ? undefined : decorations.get(group.workspaceId)
    groups.add(id)
    if (!flat) accounts.set(id, group.sessions.flatMap(s => pinned && s.pinned ? [] : byId.get(s.id) ?? []))
    return {
      row: { kind: 'workspace', id, title: group.workspaceId ? group.label : t(recent ? 'group.recent' : 'group.ungrouped'),
        account: parents.get(id), pinned: item?.pinned, icon: item?.icon?.src, ...workspaceActions?.(group),
        createTitle: group.workspaceId && canStartSession(group.workspaceId) ? t('actions.newSession') : undefined },
      expanded: groupExpansion[id], recent: id === UNGROUPED_KEY && recent, members: group.sessions.map(s => s.id),
    }
  })
  const archived = rowState.archivedFilter === 'only'
  const catalog = {
    selectedAgent,
    hidden: !!presentation.external?.hideLocalWorkspaces, flat, folders, sessions: nodes.map(node => session(node)),
    archived, limit, cards: visibleCards, parents: Object.fromEntries(parents),
    toolbar: { kind: 'heading', searchable: true, ...toolbar, title: flat ? t('section.sessions') : t('section.workspaces') },
    labels: { empty: t(archived ? 'empty.noneArchived' : 'empty.none'), leave: t('empty.viewOthers'),
      projects: t('section.projects'), pinned: t('section.pinnedSessions'), ungrouped: t('group.ungrouped'),
      untitled: t('session.untitled'), noMatches: t('search.noMatches'), more: t('search.hasMore', { n: limit }),
      collapse: t('sessions.collapse'), expand: t('sessions.expand', { n: '{n}' }) },
  }
  return { catalog, groups, accounts, parents }
}
