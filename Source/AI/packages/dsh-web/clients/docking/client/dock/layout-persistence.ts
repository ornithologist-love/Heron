/**
 * Minimal, host-extensible Workbench Layout Persistence & Preset engine.
 *
 * Design boundaries:
 * 1. **Storage port (`LayoutStoragePort`)**: Desktop WebView2 hosts persist
 *    the layout document to `<local-root>/workbench-layout.v1.json` via the
 *    `heron-ai-workbench-layout-load/save` WebMessage bridge so layouts
 *    survive Sidecar dynamic-port restarts and stay ready for future native
 *    HWND floating windows. Plain browsers fall back to `localStorage`.
 * 2. **Workspace-scoped layout vs Session-only tabs**: A persisted workspace
 *    layout keeps the four Panels, recursive DockTrees, FloatingWindows, and
 *    workspace/tool tabs while stripping session-bound/ephemeral tabs
 *    (`sidechat`, `diff`) so switching sessions within a workspace preserves
 *    the user's workbench without leaking another session's side chats.
 * 3. **Presets + Lossless Reconcile**: Built-in presets (`default`, `coding`,
 *    `focus`), user-saved presets, and plugin presets describe workbench structure
 *    and tool slots; applying a preset migrates all live tabs into matching
 *    slots (or a fallback pane) without closing or unmounting them.
 */
import type { CopyKey } from '../locales.ts'
import type { ExternalWorkspacePreset } from '../../context-types.ts'
import type { SidebarState, SidebarTab, TabType } from '../state.ts'
import {
  allPanes,
  findPane,
  firstPane,
  makeEmptyPane,
  mapPane,
  removePaneAt,
  uid,
  type DockPaneNode,
  type DockTreeNode,
} from './dock-tree.ts'
import {
  DEFAULT_PANEL_SIDE,
  PANEL_SIDES,
  PANEL_SIDE_META,
  RETIRED_PANEL_SIDES,
  bySide,
  dockedSides,
  clampPanelSize,
  foldRetiredTabs,
  makeEmptyPanel,
  type PanelSide,
  type DockSide,
  type PanelState,
  type PanelViewport,
  type PanelsMap,
} from './panel-state.ts'
import {
  FLOAT_BASE_Z_INDEX,
  FLOAT_DEFAULT_HEIGHT,
  FLOAT_DEFAULT_WIDTH,
  clampFloatBounds,
  nextFloatZIndex,
  type FloatingWindowState,
} from './float-state.ts'

export const WORKBENCH_LAYOUT_VERSION = 1
export const WORKBENCH_LAYOUT_LOCAL_KEY = 'dsh-sidebar:workbench-layout:v1'
export const DEFAULT_WORKSPACE_KEY = '__default__'
const MAX_PERSISTED_WORKSPACES = 32
const HOST_BRIDGE_TIMEOUT_MS = 3000

/** Future-ready floating window persistence shape (`windowMode` / `monitor` reserved for native HWND floats). */
export interface PersistedFloatingWindow extends FloatingWindowState {
  windowMode?: 'dom' | 'native'
  monitor?: string
}

/** One workspace's live workbench geometry & workspace-scoped tabs (session-only tabs stripped). */
export interface PersistedWorkspaceLayout {
  activePane: string | null
  panels: PanelsMap
  floats: PersistedFloatingWindow[]
  /** Optional preset id this workspace was last aligned with. */
  presetId?: string
  updatedAt: number
}

/** A reusable layout template describing panel geometry, floats, and tool slots (no concrete file paths or session ids). */
export interface WorkbenchPreset {
  id: string
  name: string
  builtin?: boolean
  /** Localization key for built-in presets. */
  labelKey?: CopyKey
  panels: Record<PanelSide, { open: boolean; size: number; slotTypes: TabType[] }>
  floats: Array<{
    x: number
    y: number
    width: number
    height: number
    slotTypes: TabType[]
    windowMode?: 'dom' | 'native'
  }>
}

export type RegisteredWorkspacePreset = WorkbenchPreset & ExternalWorkspacePreset

/** Root persisted document stored by the Desktop host (or browser localStorage fallback). */
export interface WorkbenchLayoutDoc {
  version: typeof WORKBENCH_LAYOUT_VERSION
  defaultPresetId: string
  presets: Record<string, WorkbenchPreset>
  workspaces: Record<string, PersistedWorkspaceLayout>
}

/** Thin persistence port so the workbench never hardcodes WebView2 vs browser storage. */
export interface LayoutStoragePort {
  /** Synchronous best-effort read for first-paint hydration (e.g. localStorage cache). */
  loadSync?(): WorkbenchLayoutDoc | null
  /** Authoritative asynchronous read (Desktop WebView2 host file, else localStorage). */
  load(): Promise<WorkbenchLayoutDoc | null>
  /** Authoritative persist (Desktop WebView2 host atomic write + localStorage mirror). */
  save(doc: WorkbenchLayoutDoc): Promise<void>
}

/** Built-in read-only workbench presets. */
export const BUILTIN_PRESETS: readonly WorkbenchPreset[] = [
  {
    id: 'default',
    name: 'Default',
    builtin: true,
    labelKey: 'layoutPresetDefault',
    panels: {
      left: { open: false, size: PANEL_SIDE_META.left.defaultSize, slotTypes: [] },
      right: { open: false, size: PANEL_SIDE_META.right.defaultSize, slotTypes: [] },
    },
    floats: [],
  },
  {
    id: 'coding',
    name: 'Coding',
    builtin: true,
    labelKey: 'layoutPresetCoding',
    panels: {
      left: { open: true, size: 300, slotTypes: ['editor', 'git'] },
      right: { open: false, size: PANEL_SIDE_META.right.defaultSize, slotTypes: [] },
    },
    floats: [],
  },
  {
    id: 'focus',
    name: 'Focus',
    builtin: true,
    labelKey: 'layoutPresetFocus',
    panels: {
      left: { open: false, size: PANEL_SIDE_META.left.defaultSize, slotTypes: [] },
      right: { open: false, size: PANEL_SIDE_META.right.defaultSize, slotTypes: [] },
    },
    floats: [],
  },
]

/** Normalize a workspace identifier or path into a stable case-normalized key. */
export function normalizeWorkspaceKey(workspaceIdOrCwd: string | undefined): string {
  if (workspaceIdOrCwd === undefined) return DEFAULT_WORKSPACE_KEY
  const trimmed = workspaceIdOrCwd.trim()
  if (trimmed === '') return DEFAULT_WORKSPACE_KEY
  const normalized = trimmed.replace(/\\/g, '/').replace(/\/+$/, '')
  // Windows drive paths are case-insensitive; normalize to avoid duplicate entries.
  return /^[A-Za-z]:\//.test(normalized) ? normalized.toLowerCase() : normalized
}

export const NATIVE_TAB_TYPE = 'native-slot'

/** Session-owned and ephemeral tabs stay out of the shared workspace layout. */
export function isSessionOnlyTab(tab: Pick<SidebarTab, 'type' | 'sessionOnly'>): boolean {
  return tab.sessionOnly === true || tab.type === 'sidechat' || tab.type === 'diff' || tab.type === NATIVE_TAB_TYPE
}

/** Strip session-only tabs from a DockTree, reclaiming any split pane emptied by stripping. */
function stripTabsFromTree(node: DockTreeNode, shouldStrip: (tab: SidebarTab) => boolean): DockTreeNode {
  let next = node
  for (const pane of allPanes(node)) {
    const kept = pane.tabs.filter(tab => !shouldStrip(tab))
    if (kept.length === pane.tabs.length) continue
    next = mapPane(next, pane.id, (leaf) => {
      leaf.tabs = kept
      if (leaf.active === null || !kept.some(t => t.id === leaf.active)) {
        leaf.active = kept[kept.length - 1]?.id ?? null
      }
    })
    if (kept.length === 0) {
      next = removePaneAt(next, pane.id)
    }
  }
  return next
}

/** Keep explicitly session-only plugin tabs in memory, including when a session is cached. */
export function sessionLayoutForStorage(state: SidebarState): SidebarState {
  const strip = (tree: DockTreeNode): DockTreeNode => stripTabsFromTree(tree, tab => tab.sessionOnly === true)
  const panels: PanelsMap = bySide(side => ({ ...state.panels[side], tree: strip(state.panels[side].tree) }))
  const center = state.panels.center
  if (center !== undefined) {
    const tree = stripTabsFromTree(center.tree, tab => !isSessionOnlyTab(tab) || tab.sessionOnly === true)
    if (allPanes(tree).some(pane => pane.tabs.length > 0)) panels.center = { ...center, tree }
  }
  return {
    ...state,
    panels,
    floats: state.floats.map(win => ({ ...win, tree: strip(win.tree) }))
      .filter(win => allPanes(win.tree).some(pane => pane.tabs.length > 0)),
  }
}
/** Collect all session-only tabs from a SidebarState along with their hosting panel side. */
export function extractSessionOnlyTabs(state: SidebarState): Array<{ side: DockSide; tab: SidebarTab }> {
  const result: Array<{ side: DockSide; tab: SidebarTab }> = []
  for (const side of dockedSides(state.panels)) {
    for (const pane of allPanes(state.panels[side]!.tree)) {
      for (const tab of pane.tabs) {
        if (isSessionOnlyTab(tab) && tab.type !== 'diff') {
          result.push({ side, tab })
        }
      }
    }
  }
  for (const win of state.floats) {
    for (const pane of allPanes(win.tree)) {
      for (const tab of pane.tabs) {
        if (isSessionOnlyTab(tab) && tab.type !== 'diff') {
          result.push({ side: DEFAULT_PANEL_SIDE, tab })
        }
      }
    }
  }
  return result
}

/**
 * Extract the workspace-persistable snapshot from a live `SidebarState`:
 * keeps docked panel geometry, split trees, floating windows, and
 * workspace/tool tabs while stripping session-only (`sidechat` / `diff`) tabs.
 */
export function extractWorkspaceLayout(state: SidebarState, presetId?: string): PersistedWorkspaceLayout {
  const panels: PanelsMap = bySide((side): PanelState => ({
    side,
    open: state.panels[side].open,
    size: state.panels[side].size,
    tree: stripTabsFromTree(state.panels[side].tree, isSessionOnlyTab),
  }))
  const center = state.panels.center
  if (center !== undefined) panels.center = { ...center, tree: stripTabsFromTree(center.tree, isSessionOnlyTab) }
  const floats: PersistedFloatingWindow[] = []
  for (const win of state.floats) {
    const stripped = stripTabsFromTree(win.tree, isSessionOnlyTab)
    if (allPanes(stripped).every(pane => pane.tabs.length === 0)) continue
    floats.push({ ...win, tree: stripped })
  }
  const activeStillValid = state.activePane !== null && (
    dockedSides(panels).some(side => findPane(panels[side]!.tree, state.activePane!) !== undefined)
    || floats.some(win => findPane(win.tree, state.activePane!) !== undefined)
  )
  return {
    activePane: activeStillValid ? state.activePane : firstPane(panels[DEFAULT_PANEL_SIDE].tree).id,
    panels,
    floats,
    ...(presetId === undefined ? {} : { presetId }),
    updatedAt: Date.now(),
  }
}

/** Build an empty default layout document. */
export function makeEmptyLayoutDoc(): WorkbenchLayoutDoc {
  return {
    version: WORKBENCH_LAYOUT_VERSION,
    defaultPresetId: 'default',
    presets: {},
    workspaces: {},
  }
}

/** Resolve a preset by id across built-in, user-defined, and registered presets. */
export function findPreset(
  doc: WorkbenchLayoutDoc,
  presetId: string,
  external: readonly WorkbenchPreset[] = [],
): WorkbenchPreset | undefined {
  return BUILTIN_PRESETS.find(p => p.id === presetId)
    ?? (Object.hasOwn(doc.presets, presetId) ? doc.presets[presetId] : undefined)
    ?? external.find(p => p.id === presetId)
}

/** List built-ins, user presets sorted by name, then plugin presets in registration order. */
export function listPresets(doc: WorkbenchLayoutDoc, external: readonly WorkbenchPreset[] = []): WorkbenchPreset[] {
  const custom = Object.values(doc.presets).sort((a, b) => a.name.localeCompare(b.name))
  return [...BUILTIN_PRESETS, ...custom, ...external]
}

/** The first registered preset whose predicate claims the workspace. */
export function matchWorkspacePreset(
  presets: readonly RegisteredWorkspacePreset[],
  workspace: Parameters<NonNullable<ExternalWorkspacePreset['match']>>[0],
): RegisteredWorkspacePreset | undefined {
  return presets.find(preset => {
    try {
      return preset.match?.(workspace) === true
    } catch (error) {
      console.error(`[dsh-better-sidebar] workspace preset "${preset.id}" matcher error:`, error)
      return false
    }
  })
}

/** Capture the current live workbench geometry & tool-slot types into a reusable custom Preset. */
export function capturePresetFromState(state: SidebarState, id: string, name: string): WorkbenchPreset {
  const slotTypesOf = (tree: DockTreeNode): TabType[] => {
    const seen = new Set<TabType>()
    for (const pane of allPanes(tree)) {
      for (const tab of pane.tabs) {
        if (!isSessionOnlyTab(tab)) seen.add(tab.type)
      }
    }
    return [...seen]
  }
  return {
    id,
    name: name.trim() || id,
    builtin: false,
    panels: bySide(side => ({
      open: state.panels[side].open,
      size: state.panels[side].size,
      slotTypes: slotTypesOf(state.panels[side].tree),
    })),
    floats: state.floats.map(win => ({
      x: win.x,
      y: win.y,
      width: win.width,
      height: win.height,
      slotTypes: slotTypesOf(win.tree),
    })),
  }
}

/** Build a fresh template tab for a preset slot when no live tab of that type exists yet. */
function makeTemplateTab(type: TabType): SidebarTab {
  if (type === 'editor') {
    return { id: 'editor', type: 'editor', title: 'Files', meta: { treeOpen: true } }
  }
  if (type === 'terminal-bottom') {
    const instance = uid('term')
    return { id: `terminal-bottom:${instance}`, type: 'terminal-bottom', title: 'Terminal', meta: { terminalInstance: instance } }
  }
  return { id: type, type, title: type }
}

/**
 * Apply a `WorkbenchPreset` to a `SidebarState` **losslessly**:
 * - Rebuilds panel open/size geometry and float frames according to the preset.
 * - Migrates EVERY currently open live tab into the matching preset slot (or
 *   a fallback pane), preserving tab ids so `TabLifecycleHost` never unmounts
 *   live terminals, editors, or side chats.
 * - Opens template tool tabs declared by the preset if none of that type are open.
 * - When `seedMissingSlots` is false (e.g. `focus`), keeps only existing live tabs.
 */
export function applyPresetToState(
  state: SidebarState,
  preset: WorkbenchPreset,
  viewport: PanelViewport,
  options: { seedMissingSlots?: boolean } = {},
): SidebarState {
  const seedMissing = options.seedMissingSlots !== false
  const liveTabs: SidebarTab[] = [
    ...PANEL_SIDES.flatMap(side => allPanes(state.panels[side].tree).flatMap(pane => pane.tabs)),
    ...state.floats.flatMap(win => allPanes(win.tree).flatMap(pane => pane.tabs)),
  ]
  const claimed = new Set<string>()

  const takeMatching = (slotTypes: readonly TabType[]): SidebarTab[] => {
    const picked: SidebarTab[] = []
    for (const type of slotTypes) {
      const matches = liveTabs.filter(tab => !claimed.has(tab.id) && tab.type === type)
      if (matches.length > 0) {
        for (const tab of matches) {
          claimed.add(tab.id)
          picked.push(tab)
        }
      } else if (seedMissing && !isSessionOnlyTab({ type })) {
        picked.push(makeTemplateTab(type))
      }
    }
    return picked
  }

  const panels = bySide((side): PanelState => {
    const spec = preset.panels[side]
    const tabs = takeMatching(spec.slotTypes)
    const pane: DockPaneNode = {
      kind: 'leaf',
      id: firstPane(state.panels[side].tree).id,
      tabs,
      active: tabs[tabs.length - 1]?.id ?? null,
    }
    return {
      side,
      open: spec.open,
      size: clampPanelSize(side, spec.size, viewport),
      tree: pane,
    }
  })

  const floats: FloatingWindowState[] = []
  let z = FLOAT_BASE_Z_INDEX
  for (const spec of preset.floats) {
    const tabs = takeMatching(spec.slotTypes)
    if (tabs.length === 0) continue
    const clamped = clampFloatBounds({
      x: spec.x,
      y: spec.y,
      width: spec.width,
      height: spec.height,
    }, viewport)
    floats.push({
      id: uid('float'),
      ...clamped,
      zIndex: z++,
      tree: {
        kind: 'leaf',
        id: uid('pane'),
        tabs,
        active: tabs[tabs.length - 1]?.id ?? null,
      },
    })
  }

  // Re-home any unclaimed live tabs (e.g. open files, side chats, third-party panels)
  // so applying a preset NEVER silently closes live user work.
  const leftovers = liveTabs.filter(tab => !claimed.has(tab.id))
  if (leftovers.length > 0) {
    const fallbackSide = PANEL_SIDES.find(side => panels[side].open) ?? DEFAULT_PANEL_SIDE
    const fallbackPane = firstPane(panels[fallbackSide].tree)
    panels[fallbackSide] = {
      ...panels[fallbackSide],
      tree: mapPane(panels[fallbackSide].tree, fallbackPane.id, (leaf) => {
        leaf.tabs = [...leaf.tabs, ...leftovers]
        if (leaf.active === null) leaf.active = leftovers[leftovers.length - 1]?.id ?? null
      }),
    }
  }

  const firstOpen = PANEL_SIDES.find(side => panels[side].open) ?? DEFAULT_PANEL_SIDE
  return {
    ...state,
    panels: { ...panels, ...(state.panels.center === undefined ? {} : { center: state.panels.center }) },
    floats,
    activePane: firstPane(panels[firstOpen].tree).id,
  }
}

/**
 * Hydrate a `SidebarState` from a `PersistedWorkspaceLayout` while preserving
 * the current session's own session-only tabs (`sidechat`) and metadata.
 */
export function applyWorkspaceLayoutToState(
  base: SidebarState,
  layout: PersistedWorkspaceLayout,
  viewport: PanelViewport,
): SidebarState {
  const sessionTabs = extractSessionOnlyTabs(base)
  let panels: PanelsMap = bySide((side): PanelState => {
    const persisted = layout.panels[side]
    return {
      side,
      open: persisted.open,
      size: clampPanelSize(side, persisted.size, viewport),
      tree: structuredClone(persisted.tree),
    }
  })
  if (layout.panels.center !== undefined) panels.center = structuredClone(layout.panels.center)
  const floats: FloatingWindowState[] = layout.floats.map((win, index) => {
    const clamped = clampFloatBounds({ x: win.x, y: win.y, width: win.width, height: win.height }, viewport)
    return {
      id: win.id,
      ...clamped,
      zIndex: Math.max(FLOAT_BASE_Z_INDEX + index, win.zIndex),
      ...(win.originSide === undefined ? {} : { originSide: win.originSide }),
      tree: structuredClone(win.tree),
    }
  })

  // Re-attach the current session's own session-only tabs (e.g. sidechat) so they never vanish or leak.
  for (const { side, tab } of sessionTabs) {
    const alreadyPresent = dockedSides(panels).some(s => allPanes(panels[s]!.tree).some(p => p.tabs.some(t => t.id === tab.id)))
      || floats.some(w => allPanes(w.tree).some(p => p.tabs.some(t => t.id === tab.id)))
    if (alreadyPresent) continue
    const target = panels[side] ?? panels[DEFAULT_PANEL_SIDE]
    const targetPane = firstPane(target.tree)
    panels = { ...panels, [target.side]: {
      ...target,
      tree: mapPane(target.tree, targetPane.id, (leaf) => {
        leaf.tabs = [...leaf.tabs, tab]
        if (leaf.active === null) leaf.active = tab.id
      }),
    } }
  }

  const activeValid = layout.activePane !== null && (
    dockedSides(panels).some(side => findPane(panels[side]!.tree, layout.activePane!) !== undefined)
    || floats.some(win => findPane(win.tree, layout.activePane!) !== undefined)
  )
  return {
    ...base,
    panels,
    floats,
    activePane: activeValid ? layout.activePane : firstPane(panels[DEFAULT_PANEL_SIDE].tree).id,
  }
}

/** Validate & normalize a raw JSON value into a safe `WorkbenchLayoutDoc`. */
export function sanitizeLayoutDoc(
  raw: unknown,
  sanitizeTree: (node: unknown) => DockTreeNode | undefined,
  viewport: PanelViewport,
): WorkbenchLayoutDoc {
  const empty = makeEmptyLayoutDoc()
  if (raw === null || typeof raw !== 'object') return empty
  const rec = raw as Record<string, unknown>

  const presets: Record<string, WorkbenchPreset> = {}
  if (rec.presets !== null && typeof rec.presets === 'object' && !Array.isArray(rec.presets)) {
    for (const [id, entry] of Object.entries(rec.presets as Record<string, unknown>)) {
      if (id === '' || BUILTIN_PRESETS.some(b => b.id === id)) continue
      if (entry === null || typeof entry !== 'object') continue
      const p = entry as Record<string, unknown>
      const name = typeof p.name === 'string' && p.name.trim() !== '' ? p.name.trim() : id
      const rawPanels = p.panels !== null && typeof p.panels === 'object' ? p.panels as Record<string, unknown> : {}
      const slotTypesOf = (key: string): TabType[] => {
        const s = rawPanels[key] !== null && typeof rawPanels[key] === 'object' ? rawPanels[key] as Record<string, unknown> : {}
        return Array.isArray(s.slotTypes) ? (s.slotTypes as unknown[]).filter((t): t is string => typeof t === 'string' && t !== '') : []
      }
      const panels = bySide(side => {
        const s = rawPanels[side] !== null && typeof rawPanels[side] === 'object'
          ? rawPanels[side] as Record<string, unknown>
          : {}
        // A preset saved while left / top still docked folds those slots into the side replacing them.
        const retired = (Object.keys(RETIRED_PANEL_SIDES) as Array<keyof typeof RETIRED_PANEL_SIDES>)
          .filter(key => RETIRED_PANEL_SIDES[key] === side)
        const retiredOpen = retired.some(key => (rawPanels[key] as Record<string, unknown> | undefined)?.open === true)
        return {
          open: s.open === true || retiredOpen,
          size: typeof s.size === 'number' && Number.isFinite(s.size) ? s.size : PANEL_SIDE_META[side].defaultSize,
          slotTypes: [...new Set([...slotTypesOf(side), ...retired.flatMap(slotTypesOf)])],
        }
      })
      const floats: WorkbenchPreset['floats'] = []
      if (Array.isArray(p.floats)) {
        for (const f of p.floats) {
          if (f === null || typeof f !== 'object') continue
          const fr = f as Record<string, unknown>
          floats.push({
            x: typeof fr.x === 'number' && Number.isFinite(fr.x) ? fr.x : 120,
            y: typeof fr.y === 'number' && Number.isFinite(fr.y) ? fr.y : 80,
            width: typeof fr.width === 'number' && Number.isFinite(fr.width) ? fr.width : FLOAT_DEFAULT_WIDTH,
            height: typeof fr.height === 'number' && Number.isFinite(fr.height) ? fr.height : FLOAT_DEFAULT_HEIGHT,
            slotTypes: Array.isArray(fr.slotTypes)
              ? (fr.slotTypes as unknown[]).filter((t): t is string => typeof t === 'string' && t !== '')
              : [],
            ...(fr.windowMode === 'dom' || fr.windowMode === 'native' ? { windowMode: fr.windowMode } : {}),
          })
        }
      }
      presets[id] = { id, name, builtin: false, panels, floats }
    }
  }

  const workspaces: Record<string, PersistedWorkspaceLayout> = {}
  if (rec.workspaces !== null && typeof rec.workspaces === 'object' && !Array.isArray(rec.workspaces)) {
    const entries: Array<[string, PersistedWorkspaceLayout]> = []
    for (const [key, entry] of Object.entries(rec.workspaces as Record<string, unknown>)) {
      if (key === '' || entry === null || typeof entry !== 'object') continue
      const ws = entry as Record<string, unknown>
      const rawPanels = ws.panels !== null && typeof ws.panels === 'object' ? ws.panels as Record<string, unknown> : {}
      const panels: PanelsMap = bySide((side): PanelState => {
        const rawSide = rawPanels[side] !== null && typeof rawPanels[side] === 'object'
          ? rawPanels[side] as Record<string, unknown>
          : undefined
        if (rawSide === undefined) return makeEmptyPanel(side, makeEmptyPane())
        const size = typeof rawSide.size === 'number' && Number.isFinite(rawSide.size)
          ? rawSide.size
          : PANEL_SIDE_META[side].defaultSize
        const tree = sanitizeTree(rawSide.tree) ?? makeEmptyPane()
        return {
          side,
          open: rawSide.open === true,
          size: clampPanelSize(side, size, viewport),
          tree: stripTabsFromTree(tree, isSessionOnlyTab),
        }
      })
      for (const retired of Object.keys(RETIRED_PANEL_SIDES) as Array<keyof typeof RETIRED_PANEL_SIDES>) {
        const rawSide = rawPanels[retired] !== null && typeof rawPanels[retired] === 'object'
          ? rawPanels[retired] as Record<string, unknown>
          : undefined
        const retiredTree = rawSide === undefined ? undefined : sanitizeTree(rawSide.tree)
        if (retiredTree === undefined) continue
        const side = RETIRED_PANEL_SIDES[retired]
        panels[side] = foldRetiredTabs(panels[side], allPanes(stripTabsFromTree(retiredTree, isSessionOnlyTab)).flatMap(pane => pane.tabs),
          rawSide?.open === true)
      }
      const floats: PersistedFloatingWindow[] = []
      if (Array.isArray(ws.floats)) {
        for (const rawFloat of ws.floats) {
          if (rawFloat === null || typeof rawFloat !== 'object') continue
          const f = rawFloat as Record<string, unknown>
          const rawTree = sanitizeTree(f.tree)
          if (rawTree === undefined) continue
          const tree = stripTabsFromTree(rawTree, isSessionOnlyTab)
          if (allPanes(tree).every(pane => pane.tabs.length === 0)) continue
          const bounds = clampFloatBounds({
            x: typeof f.x === 'number' && Number.isFinite(f.x) ? f.x : 120,
            y: typeof f.y === 'number' && Number.isFinite(f.y) ? f.y : 80,
            width: typeof f.width === 'number' && Number.isFinite(f.width) ? f.width : FLOAT_DEFAULT_WIDTH,
            height: typeof f.height === 'number' && Number.isFinite(f.height) ? f.height : FLOAT_DEFAULT_HEIGHT,
          }, viewport)
          floats.push({
            id: typeof f.id === 'string' && f.id !== '' ? f.id : uid('float'),
            ...bounds,
            zIndex: typeof f.zIndex === 'number' && Number.isFinite(f.zIndex) && f.zIndex >= FLOAT_BASE_Z_INDEX
              ? Math.round(f.zIndex)
              : nextFloatZIndex(floats),
            ...(f.originSide === 'left' || f.originSide === 'right' || f.originSide === 'center'
              ? { originSide: f.originSide }
              : {}),
            tree,
            ...(f.windowMode === 'dom' || f.windowMode === 'native' ? { windowMode: f.windowMode } : {}),
            ...(typeof f.monitor === 'string' && f.monitor !== '' ? { monitor: f.monitor } : {}),
          })
        }
      }
      const rawCenter = rawPanels.center as { tree?: unknown } | undefined
      const center = sanitizeTree(rawCenter?.tree)
      if (center !== undefined) panels.center = { side: 'center', size: 0, open: true, tree: stripTabsFromTree(center, isSessionOnlyTab) }
      const activePane = typeof ws.activePane === 'string' ? ws.activePane : null
      entries.push([normalizeWorkspaceKey(key), {
        activePane,
        panels,
        floats,
        ...(typeof ws.presetId === 'string' && ws.presetId !== '' ? { presetId: ws.presetId } : {}),
        updatedAt: typeof ws.updatedAt === 'number' && Number.isFinite(ws.updatedAt) ? ws.updatedAt : 0,
      }])
    }
    // Enforce cap (keep most recently updated workspaces).
    entries.sort((a, b) => b[1].updatedAt - a[1].updatedAt)
    for (const [key, layout] of entries.slice(0, MAX_PERSISTED_WORKSPACES)) {
      workspaces[key] = layout
    }
  }

  const requestedDefault = typeof rec.defaultPresetId === 'string' ? rec.defaultPresetId : 'default'
  const validDefault = BUILTIN_PRESETS.some(p => p.id === requestedDefault) || presets[requestedDefault] !== undefined
    ? requestedDefault
    : 'default'

  return {
    version: WORKBENCH_LAYOUT_VERSION,
    defaultPresetId: validDefault,
    presets,
    workspaces,
  }
}

// ── Storage Port Implementations ───────────────────────────────────────────

interface WebView2Bridge {
  postMessage(message: unknown): void
}

function getWebView2Bridge(): WebView2Bridge | undefined {
  if (typeof window === 'undefined') return undefined
  const chromeObj = (window as unknown as { chrome?: { webview?: WebView2Bridge } }).chrome
  return typeof chromeObj?.webview?.postMessage === 'function' ? chromeObj.webview : undefined
}

function readLocalLayoutDoc(): WorkbenchLayoutDoc | null {
  try {
    if (typeof localStorage === 'undefined') return null
    const raw = localStorage.getItem(WORKBENCH_LAYOUT_LOCAL_KEY)
    if (raw === null) return null
    const parsed = JSON.parse(raw) as unknown
    return parsed !== null && typeof parsed === 'object' ? parsed as WorkbenchLayoutDoc : null
  } catch {
    return null
  }
}

function writeLocalLayoutDoc(doc: WorkbenchLayoutDoc): void {
  try {
    if (typeof localStorage === 'undefined') return
    localStorage.setItem(WORKBENCH_LAYOUT_LOCAL_KEY, JSON.stringify(doc))
  } catch {
    // Storage unavailable or full
  }
}

function requestHostBridge(
  bridge: WebView2Bridge,
  event: 'heron-ai-workbench-layout-load' | 'heron-ai-workbench-layout-save',
  payload?: WorkbenchLayoutDoc,
): Promise<{ ok: boolean; payload?: unknown } | null> {
  return new Promise((resolve) => {
    const id = `wl-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`
    let settled = false
    const done = (result: { ok: boolean; payload?: unknown } | null): void => {
      if (settled) return
      settled = true
      window.clearTimeout(timer)
      window.removeEventListener('message', onMessage)
      resolve(result)
    }
    const onMessage = (ev: MessageEvent): void => {
      const data = ev.data as { event?: unknown; id?: unknown; ok?: unknown; payload?: unknown } | null
      if (data === null || typeof data !== 'object') return
      if (data.event !== 'heron-ai-workbench-layout-response' || data.id !== id) return
      done({ ok: data.ok === true, payload: data.payload })
    }
    const timer = window.setTimeout(() => { done(null) }, HOST_BRIDGE_TIMEOUT_MS)
    window.addEventListener('message', onMessage)
    try {
      bridge.postMessage(payload === undefined ? { event, id } : { event, id, payload })
    } catch {
      done(null)
    }
  })
}

/**
 * Default storage port:
 * - Inside Desktop WebView2 (`window.chrome.webview`): persists to the host's
 *   `<local-root>/workbench-layout.v1.json` (survives dynamic Sidecar ports),
 *   mirroring to `localStorage` for instant same-port reloads.
 * - Outside Desktop WebView2 (plain browser / tests): persists to `localStorage`.
 */
export function createDefaultLayoutStoragePort(host?: import('../api.ts').ManagedHost): LayoutStoragePort {
  let writes = Promise.resolve()
  return {
    loadSync(): WorkbenchLayoutDoc | null {
      return readLocalLayoutDoc()
    },
    async load(): Promise<WorkbenchLayoutDoc | null> {
      const bridge = getWebView2Bridge()
      if (bridge !== undefined) {
        const response = await requestHostBridge(bridge, 'heron-ai-workbench-layout-load')
        if (response !== null && response.ok && response.payload !== undefined && response.payload !== null) {
          const doc = response.payload as WorkbenchLayoutDoc
          writeLocalLayoutDoc(doc)
          return doc
        }
      } else if (host && !host.info.gatewayOnly) {
        const saved = await host.api<WorkbenchLayoutDoc>('workbench')
        if (saved?.version === WORKBENCH_LAYOUT_VERSION) return saved
      }
      return readLocalLayoutDoc()
    },
    async save(doc: WorkbenchLayoutDoc): Promise<void> {
      writeLocalLayoutDoc(doc)
      const bridge = getWebView2Bridge()
      if (bridge !== undefined) {
        await requestHostBridge(bridge, 'heron-ai-workbench-layout-save', doc)
      } else if (host && !host.info.gatewayOnly) {
        writes = writes.catch(() => {}).then(() => host.api<void>('workbench', doc, 'PUT'))
        await writes
      }
    },
  }
}
