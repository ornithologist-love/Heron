/**
 * Per-session sidebar state: the four docked Panels (`PANEL_SIDES`), their
 * recursive DockTree split-pane layouts, open tabs, and explorer expansion
 * set. One state instance per conversation id, persisted to localStorage
 * under `dsh-sidebar:v1:<id>` so a reload restores the exact layout of the
 * session it belongs to.
 *
 * `state.panels` is the only home of panel data; every reducer here reads
 * and writes it through the side it was handed (or the side a pane / tab
 * lives in) — none of them names a particular side.
 */
import { SIDEBAR_PREFS_DEFAULTS, type SidebarPrefs } from '../prefs-shared.ts'
import {
  allPanes,
  findPane,
  firstPane,
  insertPaneAt,
  makeEmptyPane,
  mapPane,
  removePaneAt,
  resizeSplitAt,
  setIdCounter,
  splitPaneAt,
  uid,
  getIdCounter,
  type DockPaneNode,
  type DockSplitNode,
  type DockTreeNode,
  type DropZone,
  type SplitDirection,
} from './dock/dock-tree.ts'
import {
  BOTTOM_ONLY_SIDE,
  DEFAULT_PANEL_SIDE,
  SIDE_OPEN_SIDE,
  PANEL_SIDES,
  PANEL_SIDE_META,
  RETIRED_PANEL_SIDES,
  bySide,
  dockedSides,
  foldRetiredTabs,
  clampPanelSize,
  findPanelOfPane,
  findTabLocation,
  makeEmptyPanel,
  moveTabBetweenTrees,
  type MoveTarget,
  type DockSide,
  type PanelSide,
  type PanelState,
  type PanelViewport,
  type PanelsMap,
} from './dock/panel-state.ts'
import {
  FLOAT_BASE_Z_INDEX,
  FLOAT_DEFAULT_HEIGHT,
  FLOAT_DEFAULT_WIDTH,
  allPanesAcrossContainers,
  clampFloatBounds,
  detachTabToFloat,
  dockFloatToPanel,
  findContainerOfPane,
  findTabAcrossContainers,
  floatIsEmpty,
  moveTabAcrossContainers,
  moveTabToOuterEdgeAcrossContainers,
  nextFloatZIndex,
  type DockContainerRef,
  type FloatingWindowState,
  type UnifiedMoveTarget,
} from './dock/float-state.ts'
import {
  BUILTIN_PRESETS,
  DEFAULT_WORKSPACE_KEY,
  applyPresetToState,
  applyWorkspaceLayoutToState,
  capturePresetFromState,
  createDefaultLayoutStoragePort,
  extractWorkspaceLayout,
  findPreset,
  NATIVE_TAB_TYPE,
  listPresets,
  makeEmptyLayoutDoc,
  matchWorkspacePreset,
  normalizeWorkspaceKey,
  sanitizeLayoutDoc,
  sessionLayoutForStorage,
  type LayoutStoragePort,
  type PersistedWorkspaceLayout,
  type RegisteredWorkspacePreset,
  type WorkbenchLayoutDoc,
  type WorkbenchPreset,
} from './dock/layout-persistence.ts'
import type { ExternalWorkspacePreset } from '../context-types.ts'

export {
  type DockContainerRef,
  type DockPaneNode,
  type DockSide,
  type DockSplitNode,
  type DockTreeNode,
  type DropZone,
  type FloatingWindowState,
  type LayoutStoragePort,
  type MoveTarget,
  type PanelSide,
  type PersistedWorkspaceLayout,
  type SplitDirection,
  type PanelState,
  type PanelsMap,
  type UnifiedMoveTarget,
  type WorkbenchLayoutDoc,
  type WorkbenchPreset,
  BOTTOM_ONLY_SIDE,
  BUILTIN_PRESETS,
  DEFAULT_PANEL_SIDE,
  DEFAULT_WORKSPACE_KEY,
  PANEL_SIDES,
  PANEL_SIDE_META,
  RETIRED_PANEL_SIDES,
  SIDE_OPEN_SIDE,
  findPanelOfPane,
  findTabLocation,
  listPresets,
  moveTabBetweenTrees,
  normalizeWorkspaceKey,
}

/**
 * Tab type identifier. Builtins register their ids (editor / git / terminal-bottom
 * / subagent / sidechat / diff) through the sidebar service; external plugins
 * register their own (e.g. `'my-plugin:db'`). Kept as `string` so the registry
 * stays open.
 */
export type TabType = string

/** What a diff tab shows: a worktree/index change of one path, or one commit's full patch. */
export type SidebarDiffRef =
  | { kind: 'worktree'; path: string; staged: boolean; untracked?: boolean; againstHead?: boolean; worktree?: string; repoRoot?: string }
  | { kind: 'commit'; hash: string; hashFull: string; subject: string; worktree?: string; repoRoot?: string }

/** One open tab. */
export interface SidebarTab {
  id: string
  type: TabType
  title: string
  path?: string
  /** Transient 1-based line a file reference named (`a/b.c#L131`, `a/b.c:131`). */
  line?: number
  diff?: SidebarDiffRef
  /** Keep this occurrence in its session and out of the shared workspace layout. */
  sessionOnly?: boolean
  /** Plugin-owned JSON-serializable state, preserved across reloads. */
  meta?: unknown
}

export type SidebarLeaf = DockPaneNode
export type SplitNode = DockTreeNode

/** The full per-session state. */
export interface SidebarState {
  /** The pane receiving newly opened tabs (the last pane the user touched). */
  activePane: string | null
  /** Monotonic browser tab counter (ids survive reloads). */
  nextBrowser: number
  /** Explorer expansion set (absolute directory paths). */
  expanded: string[]
  /** Explorer rows highlighted by a "Show in folder" reveal (transient). */
  revealed: string[]
  /** Tab types whose page the reader has not looked at yet. */
  unread: TabType[]
  /** The four docked panels, keyed by side. */
  panels: PanelsMap
  /** Free-floating workbench windows, each hosting its own recursive DockTree. */
  floats: FloatingWindowState[]
}

/** Mint a fresh uid-based tab id. */
export function mintTabId(): string {
  return uid('tab')
}

/** The viewport the panel size caps are measured against (unbounded outside a browser). */
function currentViewport(): PanelViewport {
  const view = typeof window !== 'undefined' ? window as Partial<Window> : undefined
  return {
    width: typeof view?.innerWidth === 'number' ? view.innerWidth : Infinity,
    height: typeof view?.innerHeight === 'number' ? view.innerHeight : Infinity,
  }
}

/** Replace one panel's fields (a no-op patch keeps the state reference). */
export function updatePanel(state: SidebarState, side: DockSide, patch: Partial<Omit<PanelState, 'side'>>): SidebarState {
  const panel = state.panels[side]
  if (panel === undefined) return state
  if ((Object.keys(patch) as Array<keyof typeof patch>).every(key => panel[key] === patch[key])) return state
  return { ...state, panels: { ...state.panels, [side]: { ...panel, ...patch } } }
}

/** Replace one panel's tree. */
function withTree(state: SidebarState, side: DockSide, tree: DockTreeNode): SidebarState {
  return updatePanel(state, side, { tree })
}

export function ensureCenter(state: SidebarState): SidebarState {
  if (state.panels.center !== undefined) return state
  return { ...state, panels: { ...state.panels, center: { side: 'center', open: true, size: 0, tree: makeEmptyPane() } } }
}

function maxCounterId(parsed: unknown): number {
  let max = 0
  const consider = (id: unknown): void => {
    if (typeof id !== 'string') return
    const match = /^(?:pane|tab|split|float):(\d+)$/.exec(id)
    if (match !== null) max = Math.max(max, Number(match[1]))
  }
  const walk = (node: unknown): void => {
    if (node === null || typeof node !== 'object') return
    const record = node as Record<string, unknown>
    consider(record.id)
    if (Array.isArray(record.tabs)) {
      for (const tab of record.tabs) {
        if (tab !== null && typeof tab === 'object') consider((tab as Record<string, unknown>).id)
      }
    }
    if (Array.isArray(record.children)) {
      for (const child of record.children) walk(child)
    }
  }
  const rec = parsed as Record<string, unknown> | null
  const panels = rec?.panels as Record<string, Record<string, unknown> | undefined> | undefined
  for (const side of ['center', ...PANEL_SIDES]) walk(panels?.[side]?.tree)
  if (Array.isArray(rec?.floats)) {
    for (const win of rec.floats) {
      if (win !== null && typeof win === 'object') {
        const entry = win as Record<string, unknown>
        consider(entry.id)
        walk(entry.tree)
      }
    }
  }
  for (const legacy of Object.values(LEGACY_PANEL_FIELDS)) walk(rec?.[legacy.tree])
  return max
}

/** A fresh default state: every panel closed, holding one empty pane, no floats. */
export function makeDefaultState(): SidebarState {
  const panels = bySide(side => makeEmptyPanel(side, makeEmptyPane()))
  return {
    activePane: firstPane(panels[DEFAULT_PANEL_SIDE].tree).id,
    nextBrowser: 1,
    expanded: [],
    revealed: [],
    unread: [],
    panels,
    floats: [],
  }
}

/** All leaves of the tree, depth-first. */
export const allLeaves = allPanes

/** All leaves across every docked panel and floating window of a state. */
export function allStateLeaves(state: SidebarState): SidebarLeaf[] {
  return allPanesAcrossContainers(state.panels, state.floats)
}

/** Find the leaf containing `tabId` across docked panels and floating windows. */
export function stateLeafWithTab(
  state: SidebarState,
  tabId: string,
): { side?: PanelSide; floatId?: string; container: DockContainerRef; leaf: SidebarLeaf } | undefined {
  const loc = findTabAcrossContainers(state.panels, state.floats, tabId)
  if (loc === undefined) return undefined
  return {
    ...(loc.container.kind === 'float' ? { floatId: loc.container.floatId }
      : loc.container.side === 'center' ? {} : { side: loc.container.side }),
    container: loc.container,
    leaf: loc.pane,
  }
}

/** Find which container (docked panel or float) hosts `paneId`. */
export function containerOfPane(state: SidebarState, paneId: string): DockContainerRef | undefined {
  return findContainerOfPane(state.panels, state.floats, paneId)
}

/** Find which panel side hosts `paneId` (`undefined` if it lives in a float or is unknown). */
export function panelOfPane(state: SidebarState, paneId: string): PanelSide | undefined {
  return findPanelOfPane(state.panels, paneId)
}

/** Whether a tab is open anywhere in the session's docked panels or floating windows. */
export function tabOpenIn(state: SidebarState, tabId: string): boolean {
  return findTabAcrossContainers(state.panels, state.floats, tabId) !== undefined
}

/** Split a leaf by inserting a fresh leaf holding `tab` beside it. */
export const insertLeafAt = insertPaneAt

/**
 * The AvalonDock / VSCode drag gesture: move a tab out of its pane (in any
 * panel or floating window) and either merge it into the target (`'center'`)
 * or split the target pane with the tab in a fresh leaf (`left`/`right`/`up`/`down`).
 * The target is a pane id in any container, `{ side }`, or `{ floatId }`.
 */
export function moveTabToEdge(
  state: SidebarState,
  fromPane: string,
  tabId: string,
  target: UnifiedMoveTarget,
  zone: DropZone,
): SidebarState {
  const outcome = moveTabAcrossContainers(state.panels, state.floats, fromPane, tabId, target, zone)
  if (outcome === undefined) return state
  return { ...state, panels: outcome.panels, floats: outcome.floats, activePane: outcome.activePane }
}

/**
 * Wrap an entire docked container (`left`, `right`, or `center`) with a new
 * outer pane holding `tabId` along `zone` (`up`/`down` = full-width row,
 * `left`/`right` = full-height column).
 */
export function moveTabToOuterEdge(
  state: SidebarState,
  tabId: string,
  targetSide: DockSide,
  zone: Exclude<DropZone, 'center'>,
): SidebarState {
  const outcome = moveTabToOuterEdgeAcrossContainers(state.panels, state.floats, tabId, targetSide, zone)
  if (outcome === undefined) return state
  return { ...state, panels: outcome.panels, floats: outcome.floats, activePane: outcome.activePane }
}

/**
 * Move a tab between panes of any containers (panels or floats), or reorder
 * within the same pane. `index` is the pre-move target index, or -1 to append.
 */
export function moveTab(
  state: SidebarState,
  fromPane: string,
  tabId: string,
  target: UnifiedMoveTarget,
  index = -1,
): SidebarState {
  const outcome = moveTabAcrossContainers(state.panels, state.floats, fromPane, tabId, target, index)
  if (outcome === undefined) return state
  return { ...state, panels: outcome.panels, floats: outcome.floats, activePane: outcome.activePane }
}

/** Replace one floating window's tree (pruning the window if it becomes empty). */
function withFloatTree(state: SidebarState, floatId: string, tree: DockTreeNode): SidebarState {
  let changed = false
  const nextFloats: FloatingWindowState[] = []
  for (const win of state.floats) {
    if (win.id !== floatId) {
      nextFloats.push(win)
      continue
    }
    if (win.tree !== tree) changed = true
    const updated = win.tree === tree ? win : { ...win, tree }
    if (!floatIsEmpty(updated)) nextFloats.push(updated)
    else changed = true
  }
  return changed ? { ...state, floats: nextFloats } : state
}

/** Close a tab in any panel or float; emptied split leaves are reclaimed and empty floats close. */
export function closeTab(state: SidebarState, paneId: string, tabId: string): SidebarState {
  const container = containerOfPane(state, paneId) ?? stateLeafWithTab(state, tabId)?.container
  if (container === undefined) return state
  const tree = container.kind === 'panel'
    ? state.panels[container.side]?.tree
    : state.floats.find(w => w.id === container.floatId)?.tree
  if (tree === undefined) return state
  const targetPaneId = findPane(tree, paneId)?.id ?? stateLeafWithTab(state, tabId)?.leaf.id
  if (targetPaneId === undefined) return state
  let emptied = false
  let found = false
  const splits = mapPane(tree, targetPaneId, (leaf) => {
    if (leaf.tabs.some(tab => tab.id === tabId)) found = true
    leaf.tabs = leaf.tabs.filter(tab => tab.id !== tabId)
    if (leaf.active === tabId) leaf.active = leaf.tabs[leaf.tabs.length - 1]?.id ?? null
    if (leaf.tabs.length === 0) emptied = true
  })
  if (!found) return state
  const nextTree = emptied ? removePaneAt(splits, targetPaneId) : splits
  if (container.kind === 'panel') {
    const next = withTree(state, container.side, nextTree)
    return state.activePane === targetPaneId && findPane(nextTree, targetPaneId) === undefined
      ? { ...next, activePane: firstPane(nextTree).id } : next
  }
  const next = withFloatTree(state, container.floatId, nextTree)
  // If closing the float removed the active pane, fall back to the default panel's first pane.
  const activeStillExists = next.activePane !== null && containerOfPane(next, next.activePane) !== undefined
  return activeStillExists ? next : { ...next, activePane: firstPane(next.panels[DEFAULT_PANEL_SIDE].tree).id }
}

/**
 * Close a pane that holds no tabs: a split leaf is removed, a float's last
 * leaf closes the float, and a panel's sole root leaf collapses that panel.
 */
export function closeEmptyPane(state: SidebarState, paneId: string): SidebarState {
  const container = containerOfPane(state, paneId)
  if (container === undefined) return state
  const tree = container.kind === 'panel'
    ? state.panels[container.side]?.tree
    : state.floats.find(w => w.id === container.floatId)?.tree
  if (tree === undefined || (findPane(tree, paneId)?.tabs.length ?? 1) > 0) return state
  let next: SidebarState
  if (container.kind === 'float') next = withFloatTree(state, container.floatId, removePaneAt(tree, paneId))
  else if (tree.kind === 'leaf') next = container.side === 'center' ? state : updatePanel(state, container.side, { open: false })
  else next = withTree(state, container.side, removePaneAt(tree, paneId))
  const activeStillExists = next.activePane !== null && next.activePane !== paneId
    && containerOfPane(next, next.activePane) !== undefined
  if (activeStillExists || (container.kind === 'panel' && tree.kind === 'leaf')) return next
  return { ...next, activePane: firstPane(next.panels[DEFAULT_PANEL_SIDE].tree).id }
}

/** Activate a tab in its pane (raising the hosting float to the front when floating). */
export function activateTab(state: SidebarState, paneId: string, tabId: string): SidebarState {
  const container = containerOfPane(state, paneId) ?? stateLeafWithTab(state, tabId)?.container
  if (container === undefined) return { ...state, activePane: paneId }
  if (container.kind === 'panel') {
    const panel = state.panels[container.side]
    if (panel === undefined) return state
    const tree = mapPane(panel.tree, paneId, (leaf) => {
      if (leaf.tabs.some(tab => tab.id === tabId)) leaf.active = tabId
    })
    return { ...withTree(state, container.side, tree), activePane: paneId }
  }
  const win = state.floats.find(w => w.id === container.floatId)
  if (win === undefined) return { ...state, activePane: paneId }
  const tree = mapPane(win.tree, paneId, (leaf) => {
    if (leaf.tabs.some(tab => tab.id === tabId)) leaf.active = tabId
  })
  const raised = focusFloat(withFloatTree(state, container.floatId, tree), container.floatId)
  return { ...raised, activePane: paneId }
}

/** Mark one tab TYPE as having a page the reader has not looked at yet. */
export function markUnread(state: SidebarState, type: TabType): SidebarState {
  return state.unread.includes(type) ? state : { ...state, unread: [...state.unread, type] }
}

/** Clear one tab type's unread mark. */
export function clearUnread(state: SidebarState, type: TabType): SidebarState {
  if (!state.unread.includes(type)) return state
  return { ...state, unread: state.unread.filter(entry => entry !== type) }
}

/** Whether one tab type is currently marked unread. */
export function isUnread(state: SidebarState | undefined, type: TabType): boolean {
  return state !== undefined && state.unread.includes(type)
}

/**
 * Update the display fields of one open tab (title / path / meta) in
 * whichever container (docked panel or float) hosts it, without re-opening it.
 */
export function patchTab(
  state: SidebarState,
  tabId: string,
  patch: { title?: string; path?: string; meta?: unknown; line?: number },
): SidebarState {
  const loc = findTabAcrossContainers(state.panels, state.floats, tabId)
  if (loc === undefined) return state
  const apply = (tree: DockTreeNode): DockTreeNode => mapPane(tree, loc.pane.id, (leaf) => {
    leaf.tabs = leaf.tabs.map(tab => tab.id !== tabId ? tab : {
      ...tab,
      ...(patch.title !== undefined ? { title: patch.title } : {}),
      ...(patch.path !== undefined ? { path: patch.path } : {}),
      ...(patch.meta !== undefined ? { meta: patch.meta } : {}),
    ...(patch.line !== undefined ? { line: patch.line } : {}),
      ...(patch.path !== undefined && patch.path !== tab.path && tab.line !== undefined && patch.line === undefined
        ? { line: undefined }
        : {}),
    })
  })
  if (loc.container.kind === 'panel') {
    const panel = state.panels[loc.container.side]
    return panel === undefined ? state : withTree(state, loc.container.side, apply(panel.tree))
  }
  const floatId = loc.container.floatId
  const win = state.floats.find(w => w.id === floatId)
  if (win === undefined) return state
  return withFloatTree(state, win.id, apply(win.tree))
}

/** Update the landing line when a file link focuses an existing tab. */
function updateTabLine(state: SidebarState, leaf: SidebarLeaf, { id, line }: SidebarTab): SidebarState {
  if (line === undefined || leaf.tabs.find(tab => tab.id === id)?.line === line) return state
  return patchTab(state, id, { line })
}

/**
 * Open a tab in `side`'s panel: an already-open tab (any panel or float) is
 * focused instead; a new one lands in `preferPaneId`, else the active pane
 * when it lives in that panel, else the panel's first pane. `reveal: false`
 * places the tab without opening the panel or moving focus.
 */
export function openTabInPanel(
  state: SidebarState,
  side: DockSide,
  tab: SidebarTab,
  options: { reveal?: boolean; preferPaneId?: string } = {},
): SidebarState {
  const reveal = options.reveal !== false
  const existingLoc = stateLeafWithTab(state, tab.id)
  if (existingLoc !== undefined) {
    if (!reveal) return state
    const updated = updateTabLine(state, existingLoc.leaf, tab)
    const activated = activateTab(updated, existingLoc.leaf.id, tab.id)
    return existingLoc.container.kind === 'panel'
      ? updatePanel(activated, existingLoc.container.side, { open: true })
      : activated
  }
  const panel = state.panels[side]
  if (panel === undefined) return state
  const tree = panel.tree
  const targetId = options.preferPaneId !== undefined && findPane(tree, options.preferPaneId) !== undefined
    ? options.preferPaneId
    : state.activePane !== null && findPane(tree, state.activePane) !== undefined
      ? state.activePane
      : firstPane(tree).id
  const next = withTree(state, side, mapPane(tree, targetId, (leaf) => {
    leaf.tabs = [...leaf.tabs, tab]
    if (reveal || leaf.active === null) leaf.active = tab.id
  }))
  return reveal ? { ...updatePanel(next, side, { open: true }), activePane: targetId } : next
}

/** Open a tab directly inside a floating window's pane (`preferPaneId` or its first pane). */
export function openTabInFloat(
  state: SidebarState,
  floatId: string,
  tab: SidebarTab,
  options: { reveal?: boolean; preferPaneId?: string } = {},
): SidebarState {
  const reveal = options.reveal !== false
  const existingLoc = stateLeafWithTab(state, tab.id)
  if (existingLoc !== undefined) {
    if (!reveal) return state
    const updated = updateTabLine(state, existingLoc.leaf, tab)
    const activated = activateTab(updated, existingLoc.leaf.id, tab.id)
    return existingLoc.side !== undefined
      ? updatePanel(activated, existingLoc.side, { open: true })
      : activated
  }
  const win = state.floats.find(w => w.id === floatId)
  if (win === undefined) return openTabInPanel(state, DEFAULT_PANEL_SIDE, tab, options)
  const targetId = options.preferPaneId !== undefined && findPane(win.tree, options.preferPaneId) !== undefined
    ? options.preferPaneId
    : state.activePane !== null && findPane(win.tree, state.activePane) !== undefined
      ? state.activePane
      : firstPane(win.tree).id
  const nextTree = mapPane(win.tree, targetId, (leaf) => {
    leaf.tabs = [...leaf.tabs, tab]
    if (reveal || leaf.active === null) leaf.active = tab.id
  })
  const updated = withFloatTree(state, floatId, nextTree)
  return reveal ? { ...focusFloat(updated, floatId), activePane: targetId } : updated
}

export interface DockTabPlacement {
  paneId?: string
  destination?: 'sidebar' | 'float'
  preferNewPane?: boolean
}

/** Land a resource in the active workbench pane, or in its caller's explicit destination. */
export function openDockTab(state: SidebarState, tab: SidebarTab, options: DockTabPlacement = {}): SidebarState {
  const existing = stateLeafWithTab(state, tab.id)
  const paneId = options.destination === undefined ? options.paneId ?? state.activePane ?? undefined : undefined
  const target = paneId === undefined ? undefined : containerOfPane(state, paneId)
  const side = target?.kind === 'panel' ? target.side : activeSide(state)
  if (options.destination === 'float') {
    if (existing?.floatId !== undefined) return openTabInFloat(state, existing.floatId, tab)
    const open = openTabInPanel(state, side, tab)
    const floated = floatTab(open, tab.id)
    const origin = existing?.container.kind === 'panel' ? existing.container.side : side
    const originalPanel = state.panels[origin]
    const floatedPanel = floated.panels[origin]
    if (originalPanel === undefined || floatedPanel === undefined) return floated
    return updatePanel(floated, origin, { open: originalPanel.open,
      tree: existing === undefined ? originalPanel.tree : floatedPanel.tree })
  }
  if (options.destination === 'sidebar' && existing?.floatId !== undefined) {
    const updated = updateTabLine(state, existing.leaf, tab)
    return moveTabToEdge(updated, existing.leaf.id, tab.id, { side }, 'center')
  }
  if (existing === undefined && options.preferNewPane && paneId !== undefined && target !== undefined) {
    return openTabBeside(state, side, tab, 'row', paneId)
  }
  return target?.kind === 'float'
    ? openTabInFloat(state, target.floatId, tab, { preferPaneId: paneId })
    : openTabInPanel(state, side, tab, { preferPaneId: paneId })
}

/** Tear a tab out of its current container into a new floating window. */
export function floatTab(
  state: SidebarState,
  tabId: string,
  bounds?: { x?: number; y?: number; width?: number; height?: number },
): SidebarState {
  const viewport = currentViewport()
  const width = bounds?.width ?? FLOAT_DEFAULT_WIDTH
  const height = bounds?.height ?? FLOAT_DEFAULT_HEIGHT
  const cascade = (state.floats.length % 6) * 28
  const defaultX = Number.isFinite(viewport.width) ? Math.round((viewport.width - width) / 2) + cascade : 120 + cascade
  const defaultY = Number.isFinite(viewport.height) ? Math.round((viewport.height - height) / 2) + cascade : 80 + cascade
  const outcome = detachTabToFloat(
    state.panels,
    state.floats,
    tabId,
    { x: bounds?.x ?? defaultX, y: bounds?.y ?? defaultY, width, height },
    viewport,
  )
  if (outcome === undefined) return state
  return { ...state, panels: outcome.panels, floats: outcome.floats, activePane: outcome.activePane }
}

/** Move/resize a floating window, clamping bounds into the live viewport. */
export function setFloatBounds(
  state: SidebarState,
  floatId: string,
  patch: Partial<Pick<FloatingWindowState, 'x' | 'y' | 'width' | 'height'>>,
): SidebarState {
  const idx = state.floats.findIndex(w => w.id === floatId)
  if (idx < 0) return state
  const current = state.floats[idx]!
  const clamped = clampFloatBounds({
    x: patch.x ?? current.x,
    y: patch.y ?? current.y,
    width: patch.width ?? current.width,
    height: patch.height ?? current.height,
  }, currentViewport())
  if (
    clamped.x === current.x
    && clamped.y === current.y
    && clamped.width === current.width
    && clamped.height === current.height
  ) {
    return state
  }
  const nextFloats = [...state.floats]
  nextFloats[idx] = { ...current, ...clamped }
  return { ...state, floats: nextFloats }
}

/** Raise a floating window above all other floating windows. */
export function focusFloat(state: SidebarState, floatId: string): SidebarState {
  const idx = state.floats.findIndex(w => w.id === floatId)
  if (idx < 0) return state
  const current = state.floats[idx]!
  const maxZ = state.floats.reduce((max, w) => Math.max(max, w.zIndex), FLOAT_BASE_Z_INDEX - 1)
  if (current.zIndex === maxZ && state.floats.filter(w => w.zIndex === maxZ).length === 1) {
    return state
  }
  const nextFloats = [...state.floats]
  nextFloats[idx] = { ...current, zIndex: nextFloatZIndex(state.floats) }
  return { ...state, floats: nextFloats }
}

/** Close a floating window and all of its tabs. */
export function closeFloat(state: SidebarState, floatId: string): SidebarState {
  if (!state.floats.some(w => w.id === floatId)) return state
  const nextFloats = state.floats.filter(w => w.id !== floatId)
  const next: SidebarState = { ...state, floats: nextFloats }
  const activeStillExists = next.activePane !== null && containerOfPane(next, next.activePane) !== undefined
  return activeStillExists ? next : { ...next, activePane: firstPane(next.panels[DEFAULT_PANEL_SIDE].tree).id }
}

/** Redock all tabs of a floating window back into a docked container (`left`, `right`, or `center`). */
export function dockFloat(state: SidebarState, floatId: string, side: DockSide): SidebarState {
  const outcome = dockFloatToPanel(state.panels, state.floats, floatId, side)
  if (outcome === undefined) return state
  return { ...state, panels: outcome.panels, floats: outcome.floats, activePane: outcome.activePane }
}

/** The side whose panel hosts the active pane (or the default side). */
export function activeSide(state: SidebarState): PanelSide {
  return (state.activePane === null ? undefined : panelOfPane(state, state.activePane)) ?? DEFAULT_PANEL_SIDE
}

/** Split the active pane (in whichever panel or float hosts it). */
export function splitPane(state: SidebarState, dir: SplitDirection): SidebarState {
  const container = state.activePane === null ? undefined : containerOfPane(state, state.activePane)
  if (container?.kind === 'float') {
    const win = state.floats.find(w => w.id === container.floatId)
    if (win !== undefined && state.activePane !== null) {
      return withFloatTree(state, win.id, splitPaneAt(win.tree, state.activePane, dir))
    }
  }
  const side = container?.kind === 'panel' ? container.side : activeSide(state)
  const tree = state.panels[side]?.tree
  if (tree === undefined) return state
  const paneId = (state.activePane === null ? undefined : findPane(tree, state.activePane)?.id) ?? firstPane(tree).id
  return withTree(state, side, splitPaneAt(tree, paneId, dir))
}

/**
 * Open a tab in a fresh pane split off `paneId` (or the active pane of
 * `side`, else its first pane) and open that panel: the "open to the side"
 * gesture. When `paneId` belongs to a floating window, splits inside that float.
 */
export function openTabBeside(
  state: SidebarState,
  side: DockSide,
  tab: SidebarTab,
  dir: SplitDirection,
  paneId?: string,
): SidebarState {
  const targetContainer = paneId === undefined ? undefined : containerOfPane(state, paneId)
  if (targetContainer?.kind === 'float') {
    const win = state.floats.find(w => w.id === targetContainer.floatId)
    if (win !== undefined && paneId !== undefined) {
      const split = insertPaneAt(win.tree, paneId, dir, tab, false)
      return { ...focusFloat(withFloatTree(state, win.id, split.node), win.id), activePane: split.leafId }
    }
  }
  const dockedSide = targetContainer?.kind === 'panel' ? targetContainer.side : side
  const tree = state.panels[dockedSide]?.tree
  if (tree === undefined) return state
  const anchor = (paneId === undefined ? undefined : findPane(tree, paneId)?.id)
    ?? (state.activePane === null ? undefined : findPane(tree, state.activePane)?.id)
    ?? firstPane(tree).id
  const split = insertPaneAt(tree, anchor, dir, tab, false)
  return { ...updatePanel(state, dockedSide, { tree: split.node, open: true }), activePane: split.leafId }
}

/**
 * Open a diff tab the VSCode way: focus an existing instance if open; else
 * stack into an existing diff pane in the same container; else split `sourcePaneId`
 * vertically so the diff lands in a fresh pane below it.
 */
export function openDiffTab(state: SidebarState, sourcePaneId: string, tab: SidebarTab): SidebarState {
  if (tabOpenIn(state, tab.id)) return openTabInPanel(state, DEFAULT_PANEL_SIDE, tab)
  const container = containerOfPane(state, sourcePaneId)
  if (container?.kind === 'float') {
    const win = state.floats.find(w => w.id === container.floatId)
    if (win !== undefined) {
      const diffLeaf = allPanes(win.tree).find(leaf => leaf.tabs.some(candidate => candidate.type === 'diff'))
      if (diffLeaf !== undefined) return openTabInFloat(state, win.id, tab, { preferPaneId: diffLeaf.id })
      return openTabBeside(state, DEFAULT_PANEL_SIDE, tab, 'col', sourcePaneId)
    }
  }
  const side = container?.kind === 'panel' ? container.side : DEFAULT_PANEL_SIDE
  const panel = state.panels[side]
  if (panel === undefined) return state
  const diffLeaf = allPanes(panel.tree).find(leaf => leaf.tabs.some(candidate => candidate.type === 'diff'))
  if (diffLeaf !== undefined) return openTabInPanel(state, side, tab, { preferPaneId: diffLeaf.id })
  if (container === undefined) return openTabInPanel(state, side, tab)
  return openTabBeside(state, side, tab, 'col', sourcePaneId)
}

const SESSION_CONVERSATION_TYPE = 'workspace-conversation'

/**
 * Orca-style center canvas placement for content tabs (files, diffs, tools opened
 * from the right inspector or chat links):
 * 1. Already open anywhere → focus it in place (when `reveal !== false`).
 * 2. `forceSplit` → split the active Center pane horizontally (`row`).
 * 3. Center already has a pane hosting non-conversation content → stack into it.
 * 4. Center currently holds only conversation pane(s) → split right (`row`) so
 *    the conversation stays visible on the left and the file/diff opens beside it.
 * 5. Empty Center → open directly in Center's first pane.
 */
export function openContentInCenter(
  state: SidebarState,
  tab: SidebarTab,
  options: { reveal?: boolean; forceSplit?: boolean } = {},
): SidebarState {
  const reveal = options.reveal !== false
  const existingLoc = stateLeafWithTab(state, tab.id)
  if (existingLoc !== undefined) {
    return openTabInPanel(state, DEFAULT_PANEL_SIDE, tab, { reveal })
  }
  const center = state.panels.center
  if (center === undefined) return openTabInPanel(state, DEFAULT_PANEL_SIDE, tab, { reveal })
  if (options.forceSplit === true) {
    return openTabBeside(state, 'center', tab, 'row')
  }
  const leaves = allPanes(center.tree)
  const isContentLeaf = (leaf: DockPaneNode): boolean =>
    leaf.tabs.length > 0 && leaf.tabs.some(candidate => candidate.type !== SESSION_CONVERSATION_TYPE)
  const activeLeaf = state.activePane === null ? undefined : leaves.find(leaf => leaf.id === state.activePane)
  if (activeLeaf !== undefined && isContentLeaf(activeLeaf)) {
    return openTabInPanel(state, 'center', tab, { reveal, preferPaneId: activeLeaf.id })
  }
  const contentLeaf = leaves.find(isContentLeaf)
  if (contentLeaf !== undefined) {
    return openTabInPanel(state, 'center', tab, { reveal, preferPaneId: contentLeaf.id })
  }
  const hasConversation = leaves.some(leaf => leaf.tabs.some(candidate => candidate.type === SESSION_CONVERSATION_TYPE))
  if (hasConversation) {
    return openTabBeside(state, 'center', tab, 'row')
  }
  return openTabInPanel(state, 'center', tab, { reveal })
}

/** Expand/collapse one panel. */
export function togglePanel(state: SidebarState, side: PanelSide): SidebarState {
  return updatePanel(state, side, { open: !state.panels[side].open })
}

/** Set one panel's size, clamped by its {@link PANEL_SIDE_META} range against the viewport. */
export function setPanelSize(state: SidebarState, side: PanelSide, size: number): SidebarState {
  return updatePanel(state, side, { size: clampPanelSize(side, size, currentViewport()) })
}

/** Toggle a directory in the explorer expansion set. */
export function toggleExpanded(state: SidebarState, path: string): SidebarState {
  const expanded = state.expanded.includes(path)
    ? state.expanded.filter(item => item !== path)
    : [...state.expanded, path]
  return { ...state, expanded }
}

/**
 * The absolute ancestor directories between the explorer root (`cwd`) and each
 * given path, EXCLUDING the paths themselves.
 */
export function ancestorDirs(cwd: string | undefined, files: readonly string[]): string[] {
  const found = new Set<string>()
  const rootParts = (cwd ?? '').split(/[\\/]+/).filter(part => part !== '')
  for (const file of files) {
    if (typeof file !== 'string' || file === '') continue
    const parts = file.split(/[\\/]+/).filter(part => part !== '' && part !== '.')
    const separator = file.includes('\\') ? '\\' : '/'
    const prefix = file.startsWith('/') ? '/' : file.startsWith('\\\\') ? '\\\\' : file.startsWith('\\') ? '\\' : ''
    for (let i = rootParts.length; i < parts.length - 1; i++) {
      found.add(prefix + parts.slice(0, i + 1).join(separator))
    }
  }
  return [...found]
}

/** Reveal files in the explorer. */
export function revealPaths(state: SidebarState, cwd: string | undefined, files: readonly string[]): SidebarState {
  const revealed = files.filter(file => typeof file === 'string' && file !== '')
  if (revealed.length === 0) return state
  const expanded = new Set(state.expanded)
  for (const dir of ancestorDirs(cwd, revealed)) expanded.add(dir)
  return { ...state, expanded: [...expanded], revealed: [...revealed] }
}


/** Adjust one split divider: `index` is the left/top child index, delta in fractions. */
export const resizeSplit = resizeSplitAt

/** State-level {@link resizeSplit} route across every panel and floating window. */
export function resizeSplitIn(state: SidebarState, splitId: string, index: number, delta: number): SidebarState {
  let panels = state.panels
  for (const side of dockedSides(state.panels)) {
    const panel = state.panels[side]!
    const tree = resizeSplitAt(panel.tree, splitId, index, delta)
    if (tree !== panel.tree) panels = { ...panels, [side]: { ...panel, tree } }
  }
  const panelsChanged = panels !== state.panels
  let floatsChanged = false
  const floats = state.floats.map(win => {
    const tree = resizeSplitAt(win.tree, splitId, index, delta)
    if (tree === win.tree) return win
    floatsChanged = true
    return { ...win, tree }
  })
  if (!panelsChanged && !floatsChanged) return state
  return {
    ...state,
    ...(panelsChanged ? { panels } : {}),
    ...(floatsChanged ? { floats } : {}),
  }
}

// ── The per-session store ──────────────────────────────────────────────────

const STORAGE_PREFIX = 'dsh-sidebar:v1'

export interface SidebarSnapshot {
  sessionId: string | undefined
  state: SidebarState | undefined
  prefs: SidebarPrefs
}

const RESET_PARAM = 'dsh-sidebar-reset'

function resetRequested(): boolean {
  try {
    return new URLSearchParams(window.location.search).has(RESET_PARAM)
  } catch {
    return false
  }
}

function loadState(sessionId: string): SidebarState {
  const reset = resetRequested()
  if (reset) {
    try {
      localStorage.removeItem(`${STORAGE_PREFIX}:${sessionId}`)
    } catch {
      // Storage unavailable
    }
  }
  if (!reset) {
    try {
      const raw = localStorage.getItem(`${STORAGE_PREFIX}:${sessionId}`)
      if (raw !== null) {
        const parsed = JSON.parse(raw) as unknown
        setIdCounter(maxCounterId(parsed))
        const sanitized = sanitizeState(parsed)
        if (sanitized !== undefined) return sanitized
      }
    } catch {
      // Corrupt or unavailable storage
    }
  }
  return makeDefaultState()
}


/**
 * Pre-Step-2 persisted layouts stored two panels as flat fields. They are
 * read ONCE here (a `panels.<side>` entry wins when both exist); the store
 * only ever writes the `panels` shape back, so a migrated session drops the
 * flat fields on its next persist.
 */
const LEGACY_PANEL_FIELDS: Readonly<Partial<Record<PanelSide | keyof typeof RETIRED_PANEL_SIDES, { open: string; size: string; tree: string }>>> = {
  right: { open: 'rightOpen', size: 'rightWidth', tree: 'rightSplits' },
  bottom: { open: 'bottomOpen', size: 'bottomHeight', tree: 'bottomSplits' },
}

/** One side's persisted fields: the `panels` entry, else the legacy flat fields. */
function persistedPanel(record: Record<string, unknown>, side: DockSide | keyof typeof RETIRED_PANEL_SIDES): { open: unknown; size: unknown; tree: unknown } {
  const panels = record.panels !== null && typeof record.panels === 'object'
    ? record.panels as Record<string, unknown>
    : undefined
  const entry = panels?.[side]
  if (entry !== null && typeof entry === 'object') {
    const panel = entry as Record<string, unknown>
    return { open: panel.open, size: panel.size, tree: panel.tree }
  }
  const legacy = (LEGACY_PANEL_FIELDS as Partial<Record<string, { open: string; size: string; tree: string }>>)[side]
  if (legacy === undefined) return { open: undefined, size: undefined, tree: undefined }
  return { open: record[legacy.open], size: record[legacy.size], tree: record[legacy.tree] }
}

export function sanitizeState(parsed: unknown): SidebarState | undefined {
  if (parsed === null || typeof parsed !== 'object') return undefined
  const record = parsed as Record<string, unknown>
  const nextBrowser = typeof record.nextBrowser === 'number' && Number.isInteger(record.nextBrowser) && record.nextBrowser >= 1
    ? record.nextBrowser
    : 1
  if (typeof record.activePane !== 'string' && record.activePane !== null) return undefined
  if (!Array.isArray(record.expanded) || record.expanded.some(item => typeof item !== 'string')) return undefined
  const unread = Array.isArray(record.unread)
    ? (record.unread as unknown[]).filter((item): item is string => typeof item === 'string')
    : []
  const seen = new Set<string>()
  const reid = new Map<string, string>()
  const viewport = currentViewport()

  // Every side is rebuilt from what was persisted for it; a side the old
  // shape never had (or a malformed one) degrades to a closed empty panel.
  const panels: PanelsMap = bySide((side): PanelState => {
    const raw = persistedPanel(record, side)
    const size = typeof raw.size === 'number' && Number.isFinite(raw.size) ? raw.size : PANEL_SIDE_META[side].defaultSize
    return {
      side,
      open: raw.open === true,
      size: clampPanelSize(side, size, viewport),
      tree: pruneEmptyPanes(sanitizeNode(raw.tree, seen, reid) ?? makeEmptyPane()),
    }
  })
  // Left and top no longer dock: their tabs join the root pane of the side
  // that replaces them, which opens if the retired panel was open.
  for (const [retired, side] of Object.entries(RETIRED_PANEL_SIDES) as Array<[keyof typeof RETIRED_PANEL_SIDES, PanelSide]>) {
    const raw = persistedPanel(record, retired)
    const tree = sanitizeNode(raw.tree, seen, reid)
    panels[side] = foldRetiredTabs(panels[side], tree === undefined ? [] : allPanes(tree).flatMap(pane => pane.tabs), raw.open === true)
  }
  const center = sanitizeNode(persistedPanel(record, 'center').tree, seen, reid)
  if (center !== undefined) panels.center = { side: 'center', open: true, size: 0, tree: pruneEmptyPanes(center) }

  // Floating windows (Step 3+): missing or malformed entries degrade safely
  // without breaking legacy layouts; empty floats are pruned on load.
  const floats: FloatingWindowState[] = []
  const seenFloats = new Set<string>()
  if (Array.isArray(record.floats)) {
    for (const rawWin of record.floats) {
      if (rawWin === null || typeof rawWin !== 'object') continue
      const candidate = rawWin as Record<string, unknown>
      const rawTree = sanitizeNode(candidate.tree, seen, reid)
      if (rawTree === undefined) continue
      const tree = pruneEmptyPanes(rawTree)
      if (allPanes(tree).every(pane => pane.tabs.length === 0)) continue
      const rawId = typeof candidate.id === 'string' && candidate.id !== '' ? candidate.id : uid('float')
      const id = seenFloats.has(rawId) ? uid('float') : rawId
      seenFloats.add(id)
      const bounds = clampFloatBounds({
        x: typeof candidate.x === 'number' && Number.isFinite(candidate.x) ? candidate.x : 120,
        y: typeof candidate.y === 'number' && Number.isFinite(candidate.y) ? candidate.y : 80,
        width: typeof candidate.width === 'number' && Number.isFinite(candidate.width) ? candidate.width : FLOAT_DEFAULT_WIDTH,
        height: typeof candidate.height === 'number' && Number.isFinite(candidate.height) ? candidate.height : FLOAT_DEFAULT_HEIGHT,
      }, viewport)
      const zIndex = typeof candidate.zIndex === 'number' && Number.isFinite(candidate.zIndex) && candidate.zIndex >= FLOAT_BASE_Z_INDEX
        ? Math.round(candidate.zIndex)
        : nextFloatZIndex(floats)
      const originSide: DockSide | undefined = candidate.originSide === 'left' || candidate.originSide === 'right' || candidate.originSide === 'center'
        ? candidate.originSide
        : undefined
      floats.push({ id, ...bounds, zIndex, ...(originSide === undefined ? {} : { originSide }), tree })
    }
  }

  const requestedActivePane = typeof record.activePane === 'string'
    ? (reid.get(record.activePane) ?? record.activePane)
    : null
  const activePane = requestedActivePane === null
    ? null
    : findContainerOfPane(panels, floats, requestedActivePane) !== undefined
      ? requestedActivePane
      : firstPane(panels[DEFAULT_PANEL_SIDE].tree).id

  return {
    activePane,
    nextBrowser,
    expanded: record.expanded as string[],
    revealed: [],
    unread,
    panels,
    floats,
  }
}

function pruneEmptyPanes(node: SplitNode): SplitNode {
  const leaves = allPanes(node)
  if (!leaves.some(leaf => leaf.tabs.length > 0)) return node
  return leaves.reduce(
    (tree, leaf) => leaf.tabs.length === 0 ? removePaneAt(tree, leaf.id) : tree,
    node,
  )
}

function uniqueNodeId(id: string, seen: Set<string>, reid: Map<string, string>): string {
  if (!seen.has(id)) {
    seen.add(id)
    return id
  }
  const prefix = /^split:\d+$/.test(id) ? 'split' : 'pane'
  const fresh = uid(prefix)
  seen.add(fresh)
  reid.set(id, fresh)
  return fresh
}

function sanitizePersistedTab(tab: unknown): SidebarTab | 'diff' | undefined {
  if (tab === null || typeof tab !== 'object') return undefined
  const candidate = tab as Record<string, unknown>
  if (typeof candidate.id !== 'string' || typeof candidate.title !== 'string') return undefined
  if (candidate.type === NATIVE_TAB_TYPE) return undefined
  if (candidate.type === 'diff') return 'diff'
  if (typeof candidate.type !== 'string') return undefined
  if (candidate.type === 'explorer') {
    const meta = candidate.meta !== null && typeof candidate.meta === 'object' && !Array.isArray(candidate.meta)
      ? candidate.meta as Record<string, unknown>
      : undefined
    return { id: candidate.id, type: 'editor', title: 'Files', meta: { treeOpen: true, ...meta } }
  }
  const result: SidebarTab = {
    id: candidate.id,
    type: candidate.type,
    title: candidate.title,
    ...(typeof candidate.path === 'string' ? { path: candidate.path } : {}),
    ...(candidate.meta !== undefined ? { meta: candidate.meta } : {}),
  }
  return result
}

function sanitizeNode(node: unknown, seen: Set<string>, reid: Map<string, string>): SplitNode | undefined {
  if (node === null || typeof node !== 'object') return undefined
  const record = node as Record<string, unknown>
  if (record.kind === 'leaf' || record.kind === 'pane') {
    if (typeof record.id !== 'string' || !Array.isArray(record.tabs)) return undefined
    const tabs: SidebarTab[] = []
    let droppedDiff = false
    for (const tab of record.tabs) {
      const clean = sanitizePersistedTab(tab)
      if (clean === undefined) return undefined
      if (clean === 'diff') {
        droppedDiff = true
        continue
      }
      tabs.push(clean)
    }
    const rawActive = typeof record.active === 'string'
      ? record.active
      : typeof record.activeTabId === 'string'
        ? record.activeTabId
        : null
    if (rawActive !== null && !tabs.some(tab => tab.id === rawActive) && !droppedDiff) return undefined
    return {
      kind: 'leaf',
      id: uniqueNodeId(record.id, seen, reid),
      tabs,
      active: rawActive !== null && tabs.some(tab => tab.id === rawActive) ? rawActive : null,
    }
  }
  if (record.kind === 'split') {
    if (typeof record.id !== 'string' || (record.dir !== 'row' && record.dir !== 'col')) return undefined
    if (!Array.isArray(record.children) || !Array.isArray(record.sizes)) return undefined
    const children: SplitNode[] = []
    for (const child of record.children) {
      const clean = sanitizeNode(child, seen, reid)
      if (clean === undefined) return undefined
      children.push(clean)
    }
    if (children.length < 2) return undefined
    if (
      record.sizes.length !== children.length
      || record.sizes.some(size => typeof size !== 'number' || !Number.isFinite(size) || size <= 0)
    ) {
      return undefined
    }
    return { kind: 'split', id: uniqueNodeId(record.id, seen, reid), dir: record.dir, sizes: record.sizes as number[], children }
  }
  return undefined
}

const SESSION_STATE_CAP = 32

export class SidebarStore {
  private readonly bySession = new Map<string, SidebarState>()
  private snapshot: SidebarSnapshot = {
    sessionId: undefined,
    state: undefined,
    prefs: { ...SIDEBAR_PREFS_DEFAULTS },
  }
  private readonly listeners = new Set<() => void>()
  private readonly persistTimers = new Map<string, number>()
  private sessionStatesCache: ReadonlyMap<string, SidebarState> | undefined
  private prefs: SidebarPrefs = { ...SIDEBAR_PREFS_DEFAULTS }
  private suspended = false

  // ── Workspace-scoped workbench layout & preset persistence ──
  private readonly layoutPort: LayoutStoragePort
  private layoutDoc: WorkbenchLayoutDoc
  private readonly byWorkspace = new Map<string, { expanded: string[]; nextBrowser: number }>()
  private workspacePresets: readonly RegisteredWorkspacePreset[] = []
  private workspaceKey: string | undefined
  private workspacePath: string | undefined
  private layoutHydrated = false
  private layoutHydratePromise: Promise<void> | undefined
  private readonly dirtyWorkspacesBeforeHydrate = new Set<string>()
  private layoutSavePending = false
  private layoutPersistTimer: number | undefined

  constructor(layoutPort: LayoutStoragePort = createDefaultLayoutStoragePort()) {
    this.layoutPort = layoutPort
    const rawSync = layoutPort.loadSync?.() ?? null
    this.layoutDoc = rawSync === null ? makeEmptyLayoutDoc() : this.sanitizeDoc(rawSync)
  }

  private sanitizeDoc(raw: unknown): WorkbenchLayoutDoc {
    const seen = new Set<string>()
    const reid = new Map<string, string>()
    const doc = sanitizeLayoutDoc(raw, node => {
      const clean = sanitizeNode(node, seen, reid)
      return clean === undefined ? undefined : pruneEmptyPanes(clean)
    }, currentViewport())
    // Advance shared id counter past any persisted workspace pane/split/float ids.
    for (const ws of Object.values(doc.workspaces)) {
      setIdCounter(Math.max(getIdCounter(), maxCounterId(ws)))
    }
    return doc
  }

  /** Authoritative asynchronous hydration from the Desktop host (or browser storage). */
  hydrateLayout(): Promise<void> {
    if (this.layoutHydrated) return Promise.resolve()
    if (this.layoutHydratePromise !== undefined) return this.layoutHydratePromise
    this.layoutHydratePromise = Promise.resolve(this.layoutPort.load())
      .catch(() => null)
      .then((raw) => {
        this.layoutHydrated = true
        const dirty = this.dirtyWorkspacesBeforeHydrate
        if (raw !== null) {
          const loaded = this.sanitizeDoc(raw)
          // Keep layouts explicitly changed in this window while the host read was pending.
          if (dirty.size > 0) {
            loaded.presets = { ...loaded.presets, ...this.layoutDoc.presets }
            for (const key of dirty) {
              const local = this.layoutDoc.workspaces[key]
              if (local !== undefined) {
                loaded.workspaces = { ...loaded.workspaces, [key]: local }
              }
            }
          }
          this.layoutDoc = loaded
        }
        const key = this.workspaceKey
        if (key !== undefined && !dirty.has(key)) {
          this.updateActiveLayout(state => raw === null
            ? this.applyMatchingWorkspacePreset(state, key)
            : this.composeWithWorkspaceLayout(state, key))
        }
        dirty.clear()
        if (this.layoutSavePending) {
          this.layoutSavePending = false
          this.scheduleLayoutSave()
        }
        this.notify()
      })
    return this.layoutHydratePromise
  }

  /** Bind the active workspace key so layout geometry persists per workspace across sessions. */
  setWorkspace(rawWorkspaceKey: string | undefined, workspacePath?: string): void {
    void this.hydrateLayout()
    const key = normalizeWorkspaceKey(rawWorkspaceKey)
    const previousKey = this.workspaceKey
    if (previousKey === key && this.workspacePath === workspacePath) return
    this.workspaceKey = key
    this.workspacePath = workspacePath
    this.updateActiveLayout(state => {
      if (previousKey === key) return this.applyMatchingWorkspacePreset(state, key)
      // Keep only session-owned tabs when switching the active session to a different workspace.
      const base = previousKey === undefined ? state : this.freshSessionBase(state)
      return this.composeWithWorkspaceLayout(base, key)
    })
    this.notify()
  }

  private updateActiveLayout(compose: (state: SidebarState) => SidebarState): void {
    const sessionId = this.snapshot.sessionId
    const state = this.snapshot.state
    if (sessionId === undefined || state === undefined) return
    const next = compose(state)
    if (next !== state) {
      this.snapshot = { ...this.snapshot, state: next }
      this.putSession(sessionId, next)
    }
  }

  private freshSessionBase(current: SidebarState): SidebarState {
    const fresh = makeDefaultState()
    return {
      ...applyWorkspaceLayoutToState(current, extractWorkspaceLayout(fresh), currentViewport()),
      expanded: [],
      revealed: [],
    }
  }

  getWorkspaceKey(): string | undefined {
    return this.workspaceKey
  }

  getLayoutDoc(): WorkbenchLayoutDoc {
    return this.layoutDoc
  }

  getRegisteredWorkspacePresets(): readonly WorkbenchPreset[] {
    return this.workspacePresets
  }

  registerWorkspacePreset(preset: ExternalWorkspacePreset): () => void {
    if (preset.id.trim() === '') {
      throw new Error('[dsh-better-sidebar] workspace preset id must not be empty')
    }
    if (findPreset(this.layoutDoc, preset.id, this.workspacePresets) !== undefined) {
      throw new Error(`[dsh-better-sidebar] workspace preset "${preset.id}" already registered`)
    }
    const registered: RegisteredWorkspacePreset = {
      id: preset.id, name: preset.name, match: preset.match, panels: preset.panels, floats: preset.floats ?? [],
    }
    this.workspacePresets = [...this.workspacePresets, registered]
    const key = this.workspaceKey
    if (key !== undefined) {
      this.updateActiveLayout(state => this.applyMatchingWorkspacePreset(state, key))
    }
    this.notify()
    return () => {
      if (!this.workspacePresets.includes(registered)) return
      this.workspacePresets = this.workspacePresets.filter(p => p !== registered)
      this.notify()
    }
  }

  getActivePresetId(): string | undefined {
    if (this.workspaceKey === undefined) return this.layoutDoc.defaultPresetId
    return this.layoutDoc.workspaces[this.workspaceKey]?.presetId ?? this.layoutDoc.defaultPresetId
  }

  /** Apply an available preset losslessly to the active workbench. */
  applyPreset(presetId: string): void {
    const preset = findPreset(this.layoutDoc, presetId, this.workspacePresets)
    const sessionId = this.snapshot.sessionId
    const state = this.snapshot.state
    if (preset === undefined || sessionId === undefined || state === undefined) return
    const next = applyPresetToState(state, preset, currentViewport(), {
      seedMissingSlots: preset.id !== 'focus',
    })
    this.snapshot = { sessionId, state: next, prefs: this.prefs }
    this.putSession(sessionId, next)
    this.schedulePersist(sessionId, next)
    this.recordWorkspaceLayout(next, preset.id)
    this.notify()
  }

  /** Save the current workbench layout as a named custom preset. */
  saveCurrentAsPreset(name: string): string | undefined {
    const state = this.snapshot.state
    const trimmed = name.trim()
    if (state === undefined || trimmed === '') return undefined
    const existing = Object.values(this.layoutDoc.presets).find(p => p.name.toLowerCase() === trimmed.toLowerCase())
    const id = existing?.id ?? `custom-${Date.now().toString(36)}`
    const preset = capturePresetFromState(state, id, trimmed)
    this.layoutDoc = {
      ...this.layoutDoc,
      presets: { ...this.layoutDoc.presets, [id]: preset },
    }
    this.recordWorkspaceLayout(state, id)
    this.notify()
    return id
  }

  /** Remove a user-defined preset (built-in presets cannot be deleted). */
  deletePreset(presetId: string): void {
    if (this.layoutDoc.presets[presetId] === undefined) return
    const nextPresets = { ...this.layoutDoc.presets }
    delete nextPresets[presetId]
    const defaultPresetId = this.layoutDoc.defaultPresetId === presetId ? 'default' : this.layoutDoc.defaultPresetId
    this.layoutDoc = { ...this.layoutDoc, defaultPresetId, presets: nextPresets }
    this.scheduleLayoutSave()
    this.notify()
  }

  /** Choose which preset new workspaces inherit by default. */
  setDefaultPreset(presetId: string): void {
    if (findPreset(this.layoutDoc, presetId) === undefined) return
    if (this.layoutDoc.defaultPresetId === presetId) return
    this.layoutDoc = { ...this.layoutDoc, defaultPresetId: presetId }
    this.scheduleLayoutSave()
    this.notify()
  }

  /** Reset the current workspace back to the default preset (losslessly keeping live tabs). */
  resetWorkspaceLayout(): void {
    const targetPreset = findPreset(this.layoutDoc, this.layoutDoc.defaultPresetId) ?? BUILTIN_PRESETS[0]!
    if (this.workspaceKey !== undefined && this.layoutDoc.workspaces[this.workspaceKey] !== undefined) {
      const nextWorkspaces = { ...this.layoutDoc.workspaces }
      delete nextWorkspaces[this.workspaceKey]
      this.layoutDoc = { ...this.layoutDoc, workspaces: nextWorkspaces }
    }
    this.applyPreset(targetPreset.id)
  }

  private composeWithWorkspaceLayout(state: SidebarState, workspaceKey: string): SidebarState {
    const wsMeta = this.byWorkspace.get(workspaceKey)
    const withWsMeta = (next: SidebarState): SidebarState => wsMeta === undefined
      ? next
      : { ...next, expanded: [...wsMeta.expanded], nextBrowser: Math.max(next.nextBrowser, wsMeta.nextBrowser) }
    if (Object.hasOwn(this.layoutDoc.workspaces, workspaceKey)) {
      return withWsMeta(applyWorkspaceLayoutToState(state, this.layoutDoc.workspaces[workspaceKey]!, currentViewport()))
    }
    const matched = this.applyMatchingWorkspacePreset(state, workspaceKey)
    if (matched !== state) return withWsMeta(matched)
    if (this.layoutDoc.defaultPresetId !== 'default') {
      const preset = findPreset(this.layoutDoc, this.layoutDoc.defaultPresetId)
      if (preset !== undefined) {
        return withWsMeta(applyPresetToState(state, preset, currentViewport(), { seedMissingSlots: preset.id !== 'focus' }))
      }
    }
    return withWsMeta(state)
  }

  private applyMatchingWorkspacePreset(state: SidebarState, workspaceKey: string): SidebarState {
    // A missing local cache entry says nothing about the authoritative Desktop layout.
    if (!this.layoutHydrated || workspaceKey === DEFAULT_WORKSPACE_KEY
      || Object.hasOwn(this.layoutDoc.workspaces, workspaceKey)) return state
    const preset = matchWorkspacePreset(this.workspacePresets, { workspaceKey, workspacePath: this.workspacePath })
    if (preset === undefined) return state
    const applied = applyPresetToState(state, preset, currentViewport(), { seedMissingSlots: true })
    this.recordWorkspaceLayout(applied, preset.id)
    return applied
  }

  private recordWorkspaceLayout(state: SidebarState, presetId?: string): void {
    if (this.workspaceKey === undefined) return
    if (!this.layoutHydrated) this.dirtyWorkspacesBeforeHydrate.add(this.workspaceKey)
    this.byWorkspace.set(this.workspaceKey, {
      expanded: [...state.expanded],
      nextBrowser: state.nextBrowser,
    })
    const keepPreset = presetId ?? this.layoutDoc.workspaces[this.workspaceKey]?.presetId
    const extracted = extractWorkspaceLayout(state, keepPreset)
    this.layoutDoc = {
      ...this.layoutDoc,
      workspaces: {
        ...this.layoutDoc.workspaces,
        [this.workspaceKey]: extracted,
      },
    }
    this.scheduleLayoutSave()
  }

  private scheduleLayoutSave(): void {
    if (!this.layoutHydrated) {
      this.layoutSavePending = true
      void this.hydrateLayout()
      return
    }
    if (typeof window === 'undefined') {
      void this.layoutPort.save(this.layoutDoc)
      return
    }
    if (this.layoutPersistTimer !== undefined) window.clearTimeout(this.layoutPersistTimer)
    this.layoutPersistTimer = window.setTimeout(() => {
      this.layoutPersistTimer = undefined
      void this.layoutPort.save(this.layoutDoc)
    }, 250)
  }

  setSuspended(suspended: boolean): void {
    if (this.suspended === suspended) return
    this.suspended = suspended
    this.notify()
  }

  getSuspended(): boolean {
    return this.suspended
  }

  setPrefs(prefs: SidebarPrefs): void {
    this.prefs = { ...prefs }
    this.snapshot = { ...this.snapshot, prefs: this.prefs }
    this.notify()
  }

  getPrefs(): SidebarPrefs {
    return { ...this.prefs }
  }

  setSession(sessionId: string | undefined, workspaceKey?: string, workspacePath?: string): void {
    if (sessionId !== undefined) void this.hydrateLayout()
    if (this.snapshot.sessionId === sessionId) {
      if (workspaceKey !== undefined) this.setWorkspace(workspaceKey, workspacePath)
      return
    }
    if (workspaceKey !== undefined) {
      this.workspaceKey = normalizeWorkspaceKey(workspaceKey)
      this.workspacePath = workspacePath
    }
    if (sessionId === undefined) {
      this.snapshot = { sessionId: undefined, state: undefined, prefs: this.prefs }
    } else {
      const cached = this.bySession.get(sessionId)
      let state = cached ?? loadState(sessionId)
      if (cached !== undefined) {
        setIdCounter(Math.max(getIdCounter(), maxCounterId(state)))
      }
      if (this.workspaceKey !== undefined) {
        state = this.composeWithWorkspaceLayout(state, this.workspaceKey)
      }
      this.snapshot = { sessionId, state, prefs: this.prefs }
      this.putSession(sessionId, state)
    }
    this.notify()
  }

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  markUnread(type: TabType): boolean {
    const state = this.snapshot.state
    if (state === undefined || state.unread.includes(type)) return false
    this.reduce(current => markUnread(current, type))
    return true
  }

  clearUnread(type: TabType, sessionId?: string): boolean {
    const state = this.snapshot.state
    const target = sessionId ?? this.snapshot.sessionId
    if (target === undefined) return false
    if (target === this.snapshot.sessionId) {
      if (state === undefined || !state.unread.includes(type)) return false
      this.reduce(current => clearUnread(current, type))
      return true
    }
    const stored = this.bySession.get(target)
    if (stored === undefined || !stored.unread.includes(type)) return false
    this.putSession(target, clearUnread(stored, type))
    return true
  }

  getSnapshot(): SidebarSnapshot {
    return this.snapshot
  }

  update(mutator: (draft: SidebarState) => void): void {
    const sessionId = this.snapshot.sessionId
    const state = this.snapshot.state
    if (sessionId === undefined || state === undefined) return
    const draft = structuredClone(state)
    mutator(draft)
    this.snapshot = { sessionId, state: draft, prefs: this.prefs }
    this.putSession(sessionId, draft)
    this.schedulePersist(sessionId, draft)
    this.recordWorkspaceLayout(draft)
    this.notify()
  }

  tabOpen(sessionId: string, tabId: string): boolean {
    const state = this.bySession.get(sessionId)
      ?? (this.snapshot.sessionId === sessionId ? this.snapshot.state : undefined)
    return state !== undefined && tabOpenIn(state, tabId)
  }

  getSessionState(sessionId: string): SidebarState | undefined {
    return this.bySession.get(sessionId)
  }

  getSessionStates(): ReadonlyMap<string, SidebarState> {
    if (this.sessionStatesCache === undefined) this.sessionStatesCache = new Map(this.bySession)
    return this.sessionStatesCache
  }

  reduce(reducer: (state: SidebarState) => SidebarState): void {
    const sessionId = this.snapshot.sessionId
    const state = this.snapshot.state
    if (sessionId === undefined || state === undefined) return
    const reduced = reducer(state)
    if (reduced === state) return
    this.snapshot = { sessionId, state: reduced, prefs: this.prefs }
    this.putSession(sessionId, reduced)
    this.schedulePersist(sessionId, reduced)
    this.recordWorkspaceLayout(reduced)
    this.notify()
  }

  reduceFor(sessionId: string, reducer: (state: SidebarState) => SidebarState): void {
    const counterBefore = getIdCounter()
    const cached = this.bySession.get(sessionId)
    const state = cached ?? loadState(sessionId)
    if (cached !== undefined) {
      setIdCounter(maxCounterId(state))
    }
    const reduced = reducer(state)
    setIdCounter(Math.max(getIdCounter(), counterBefore))
    if (reduced === state && cached !== undefined) return
    this.putSession(sessionId, reduced)
    if (reduced === state) return
    this.schedulePersist(sessionId, reduced)
  }

  private putSession(sessionId: string, state: SidebarState): void {
    this.bySession.delete(sessionId)
    this.bySession.set(sessionId, state)
    this.sessionStatesCache = undefined
    this.evictSessions()
  }

  private evictSessions(): void {
    if (this.bySession.size <= SESSION_STATE_CAP) return
    for (const id of [...this.bySession.keys()]) {
      if (this.bySession.size <= SESSION_STATE_CAP) return
      if (id === this.snapshot.sessionId) continue
      this.flushPersist(id)
      this.bySession.delete(id)
    }
  }

  private flushPersist(sessionId: string): void {
    const timer = this.persistTimers.get(sessionId)
    if (timer === undefined) return
    window.clearTimeout(timer)
    this.persistTimers.delete(sessionId)
    const state = this.bySession.get(sessionId)
    if (state !== undefined) this.writePersisted(sessionId, state)
  }

  private writePersisted(sessionId: string, state: SidebarState): void {
    try {
      localStorage.setItem(`${STORAGE_PREFIX}:${sessionId}`, JSON.stringify(sessionLayoutForStorage(state)))
    } catch {
      // Storage full or unavailable
    }
  }

  private schedulePersist(sessionId: string, state: SidebarState): void {
    const existing = this.persistTimers.get(sessionId)
    if (existing !== undefined) window.clearTimeout(existing)
    const timer = window.setTimeout(() => {
      this.persistTimers.delete(sessionId)
      this.writePersisted(sessionId, state)
    }, 200)
    this.persistTimers.set(sessionId, timer)
  }

  private notify(): void {
    for (const listener of [...this.listeners]) {
      try {
        listener()
      } catch (error) {
        console.error('[dsh-better-sidebar] store listener error:', error)
      }
    }
  }
}

export function createSidebarStore(layoutPort?: LayoutStoragePort): SidebarStore {
  return new SidebarStore(layoutPort)
}
