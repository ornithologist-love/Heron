/**
 * Data-driven Panel model: the docking sides, their geometry table, and
 * the cross-panel DockTree operations.
 *
 * `PANEL_SIDES` is the ONLY enumeration of sides — rendering, persistence,
 * layout push and tab lookup all iterate it — and `PANEL_SIDE_META` is the
 * ONLY place a side's geometry lives (axis, resize-handle edge, default /
 * min size, the conversation-column reserve that caps it, and the CSS
 * variable that pushes the center column). Nothing outside this table
 * branches on a particular side.
 */
import type { SidebarTab } from '../state.ts'
import type { CopyKey } from '../locales.ts'
import {
  allPanes,
  findPane,
  firstPane,
  insertPaneAt,
  mapPane,
  paneWithTab,
  removePaneAt,
  type DockPaneNode,
  type DockTreeNode,
  type DropZone,
  type SplitDirection,
} from './dock-tree.ts'

/**
 * The docking drawer sides, in render / iteration order. Only the left and
 * right edges open as drawers; vertical splitting lives inside any DockTree
 * (center canvas or drawers) via four-way docking rather than top/bottom drawers.
 */
export const PANEL_SIDES = ['left', 'right'] as const

export type PanelSide = typeof PANEL_SIDES[number]
export type DockSide = PanelSide | 'center'

/** Sides earlier versions docked, and the drawer their tabs and opens now land in. */
export const RETIRED_PANEL_SIDES: Readonly<Record<'top' | 'bottom', PanelSide>> = { top: 'right', bottom: 'right' }

/**
 * Append tabs restored from a retired side's tree to `panel`'s root pane
 * (skipping ids already there); the panel opens when the retired one was open.
 */
export function foldRetiredTabs(panel: PanelState, tabs: readonly SidebarTab[], open: boolean): PanelState {
  if (tabs.length === 0) return panel
  const root = firstPane(panel.tree)
  const tree = mapPane(panel.tree, root.id, (leaf) => {
    const present = new Set(leaf.tabs.map(tab => tab.id))
    leaf.tabs = [...leaf.tabs, ...tabs.filter(tab => !present.has(tab.id))]
    leaf.active ??= tabs[0]!.id
  })
  return { ...panel, tree, open: panel.open || open }
}

/** `x`: the side's size is a width; `y`: a height. */
export type PanelAxis = 'x' | 'y'

export interface PanelAxisMeta {
  /** The viewport dimension this axis is measured against. */
  viewport: 'width' | 'height'
  /** Conversation-column space every open panel on this axis must leave free. */
  reserve: number
}

/** Per-axis geometry: what the center conversation column keeps. */
export const PANEL_AXES: Readonly<Record<PanelAxis, PanelAxisMeta>> = {
  x: { viewport: 'width', reserve: 320 },
  y: { viewport: 'height', reserve: 280 },
}

export interface PanelSideMeta {
  /** The axis the size runs along. */
  axis: PanelAxis
  /** The panel edge carrying the resize strip (the edge facing the column). */
  handle: 'left' | 'right'
  /** `+1`: dragging the handle toward larger coordinates grows the panel; `-1`: shrinks it. */
  grow: 1 | -1
  /** Size of a fresh panel, px. */
  defaultSize: number
  /** Smallest size a drag or a restored layout may take, px. */
  minSize: number
  /** The `<html>` custom property that pushes the center column on this side. */
  cssVar: string
  /** The software keyboard rises under this side, so its push grows by the keyboard inset. */
  followsKeyboard: boolean
  /** Copy for the side's expand control. */
  expandLabel: CopyKey
  /** Copy for the side's collapse controls (header toggle while open, panel close button). */
  collapseLabel: CopyKey
  /** Turns the shared left-panel glyph toward this side. */
  iconTransform: string
  /** Where a collapsed panel slides to (off its own screen edge). */
  slide: string
}

/** The single geometry table every Panel consumer reads. */
export const PANEL_SIDE_META: Readonly<Record<PanelSide, PanelSideMeta>> = {
  left: {
    axis: 'x', handle: 'right', grow: 1, defaultSize: 300, minSize: 220,
    cssVar: '--dsh-sidebar-left', followsKeyboard: false,
    expandLabel: 'expandLeftPanel', collapseLabel: 'collapseLeftPanel', iconTransform: 'none', slide: 'translateX(-102%)',
  },
  right: {
    axis: 'x', handle: 'left', grow: -1, defaultSize: 420, minSize: 260,
    cssVar: '--dsh-sidebar-right', followsKeyboard: false,
    expandLabel: 'expandRightPanel', collapseLabel: 'collapseRightPanel', iconTransform: 'scaleX(-1)', slide: 'translateX(102%)',
  },
}

/** Where opens land when nothing names a side (no focused pane, no target). */
export const DEFAULT_PANEL_SIDE: PanelSide = 'right'

/** Legacy fallback side for `bottomOnly` descriptors (now docked inside the workspace). */
export const BOTTOM_ONLY_SIDE: PanelSide = 'right'

/** Where an "open to the side" (`target: 'side'`) splits a fresh pane. */
export const SIDE_OPEN_SIDE: PanelSide = 'right'

/** Viewport dimensions the size caps are measured against. */
export interface PanelViewport {
  width: number
  height: number
}

/** The largest size `side` may take on its own in `viewport` (never below its min). */
export function panelMaxSize(side: PanelSide, viewport: PanelViewport): number {
  const meta = PANEL_SIDE_META[side]
  const axis = PANEL_AXES[meta.axis]
  return Math.max(meta.minSize, viewport[axis.viewport] - axis.reserve)
}

/**
 * Clamp a requested size into `side`'s `[minSize, viewport − reserve]` range.
 * `limit` (optional) tightens the upper bound further — the combined cap
 * {@link panelSizeLimit} hands a drag — but never below `minSize`: a panel
 * that cannot fit at its minimum keeps the minimum, and the render-time
 * {@link fitPanelSizes} squeezes the axis instead.
 */
export function clampPanelSize(side: PanelSide, size: number, viewport: PanelViewport, limit?: number): number {
  const meta = PANEL_SIDE_META[side]
  const value = Number.isFinite(size) ? Math.round(size) : meta.defaultSize
  const own = panelMaxSize(side, viewport)
  const max = limit === undefined || !Number.isFinite(limit) ? own : Math.max(meta.minSize, Math.min(own, Math.floor(limit)))
  return Math.min(max, Math.max(meta.minSize, value))
}

/** What {@link fitPanelSizes} reads of one panel. */
export interface PanelSizeInput {
  open: boolean
  size: number
}

function nonNegative(value: number): number {
  return Number.isFinite(value) ? Math.max(0, value) : 0
}

/** Space the OPEN panels of `axis` may share: the viewport extent minus the column reserve. */
export function axisAvailable(axis: PanelAxis, viewport: PanelViewport): number {
  const meta = PANEL_AXES[axis]
  const extent = nonNegative(viewport[meta.viewport])
  return Math.max(0, extent - Math.min(meta.reserve, extent))
}

/**
 * Combined size fit: the sizes the panels are DRAWN at so the center column
 * keeps its axis reserve even when both panels of an axis are open
 * (left + right ≤ width − 320, top + bottom ≤ height − 280).
 *
 * Policy (static layout — render, viewport resize, opening the second panel
 * of an axis): when the open panels of one axis overflow the available space
 * they shrink PROPORTIONALLY to their requested sizes, so neither side is
 * privileged and the ratio the user set survives. A panel whose proportional
 * share would fall under its `minSize` is held at the minimum and the rest is
 * shared by the others; if even the minimums do not fit (a tiny viewport) the
 * minimums are dropped and the axis scales purely proportionally — the
 * reserve is the invariant, the minimum is not. Each result is floored to a
 * whole pixel, so the sum never exceeds the available space.
 *
 * A CLOSED panel takes no space: it is reported at its own single-panel cap
 * (what it would show sliding in alone) and is not counted in the sum. The
 * requested sizes in the store are never rewritten by this function.
 */
export function fitPanelSizes(
  panels: Readonly<Record<PanelSide, PanelSizeInput>>,
  viewport: PanelViewport,
): Record<PanelSide, number> {
  const result = bySide(side => Math.min(nonNegative(panels[side].size), axisAvailable(PANEL_SIDE_META[side].axis, viewport)))
  for (const axis of Object.keys(PANEL_AXES) as PanelAxis[]) {
    const available = axisAvailable(axis, viewport)
    const open = PANEL_SIDES.filter(side => PANEL_SIDE_META[side].axis === axis && panels[side].open)
    const requested = bySide(side => Math.min(nonNegative(panels[side].size), available))
    const total = open.reduce((sum, side) => sum + requested[side], 0)
    if (total <= available) {
      for (const side of open) result[side] = requested[side]
      continue
    }
    const minsFit = open.reduce((sum, side) => sum + Math.min(PANEL_SIDE_META[side].minSize, requested[side]), 0) <= available
    // Water-filling: pin every side whose proportional share undershoots its
    // minimum, then re-share what is left among the rest, until stable.
    const pinned = new Map<PanelSide, number>()
    for (;;) {
      const free = open.filter(side => !pinned.has(side))
      const left = available - [...pinned.values()].reduce((sum, size) => sum + size, 0)
      const freeTotal = free.reduce((sum, side) => sum + requested[side], 0)
      // `requested × left / total` (not `requested × (left / total)`): the
      // division last keeps an exact share exact before the floor.
      const share = (side: PanelSide): number => (freeTotal === 0 ? 0 : requested[side] * Math.max(0, left) / freeTotal)
      const under = minsFit
        ? free.filter(side => share(side) < Math.min(PANEL_SIDE_META[side].minSize, requested[side]))
        : []
      if (under.length === 0) {
        for (const side of free) result[side] = Math.floor(share(side))
        for (const [side, size] of pinned) result[side] = size
        break
      }
      for (const side of under) pinned.set(side, Math.min(PANEL_SIDE_META[side].minSize, requested[side]))
    }
  }
  return result
}

/**
 * The largest size `side` may be dragged to while the other open panels of
 * its axis keep the size they are drawn at: `available − Σ others`.
 *
 * Policy (drag): the panel being dragged is the one that YIELDS — its handle
 * stops where the center column would drop under its reserve, and the panel
 * across the column never moves under the pointer. (Shrinking the other panel
 * instead would make a drag on one edge resize a panel the user is not
 * touching.) `fitted` is {@link fitPanelSizes} of the layout the drag
 * started from.
 */
export function panelSizeLimit(
  side: PanelSide,
  panels: Readonly<Record<PanelSide, PanelSizeInput>>,
  fitted: Readonly<Record<PanelSide, number>>,
  viewport: PanelViewport,
): number {
  const axis = PANEL_SIDE_META[side].axis
  const others = PANEL_SIDES
    .filter(other => other !== side && PANEL_SIDE_META[other].axis === axis && panels[other].open)
    .reduce((sum, other) => sum + fitted[other], 0)
  return Math.max(0, axisAvailable(axis, viewport) - others)
}

export interface PanelState<Side extends DockSide = PanelSide> {
  side: Side
  open: boolean
  /** Width (x-axis sides) or height (y-axis sides) in px. */
  size: number
  /** The recursive split/pane tree hosted in this panel. */
  tree: DockTreeNode
}

export type PanelsMap = Record<PanelSide, PanelState> & { center?: PanelState<'center'> }

export function dockedSides(panels: PanelsMap): readonly DockSide[] {
  return panels.center === undefined ? PANEL_SIDES : ['center', ...PANEL_SIDES]
}

/** Build a per-side record by mapping every panel (iterates {@link PANEL_SIDES}). */
export function mapPanels<T>(panels: PanelsMap, map: (panel: PanelState, side: PanelSide) => T): Record<PanelSide, T> {
  return Object.fromEntries(PANEL_SIDES.map(side => [side, map(panels[side], side)])) as Record<PanelSide, T>
}

/** Build a per-side record from a factory (iterates {@link PANEL_SIDES}). */
export function bySide<T>(make: (side: PanelSide) => T): Record<PanelSide, T> {
  return Object.fromEntries(PANEL_SIDES.map(side => [side, make(side)])) as Record<PanelSide, T>
}

/** A closed, empty panel for `side` at its default size. */
export function makeEmptyPanel(side: PanelSide, tree: DockTreeNode): PanelState {
  return { side, open: false, size: PANEL_SIDE_META[side].defaultSize, tree }
}

/** Whether a panel hosts no tab at all (every pane empty). */
export function panelIsEmpty(panel: PanelState): boolean {
  return allPanes(panel.tree).every(pane => pane.tabs.length === 0)
}

/** Find which panel side owns a given `paneId` (`undefined` if none). */
export function findPanelOfPane(panels: PanelsMap, paneId: string): PanelSide | undefined {
  return PANEL_SIDES.find(side => findPane(panels[side].tree, paneId) !== undefined)
}

/** Find which panel side and pane own a given `tabId`. */
export function findTabLocation(
  panels: PanelsMap,
  tabId: string,
): { side: PanelSide; pane: DockPaneNode; tab: SidebarTab } | undefined {
  for (const side of PANEL_SIDES) {
    const pane = paneWithTab(panels[side].tree, tabId)
    if (pane !== undefined) {
      const tab = pane.tabs.find(t => t.id === tabId)!
      return { side, pane, tab }
    }
  }
  return undefined
}

/** All leaf panes across every panel, in {@link PANEL_SIDES} order. */
export function allPanesAcrossPanels(panels: PanelsMap): DockPaneNode[] {
  return PANEL_SIDES.flatMap(side => allPanes(panels[side].tree))
}

/** Where a moved tab lands: a concrete pane, or the root pane of a side. */
export type MoveTarget = string | { side: PanelSide }

/** Edge drop zones: the split direction and whether the new leaf goes first. */
const EDGE_SPLITS: Readonly<Record<Exclude<DropZone, 'center'>, { dir: SplitDirection; front: boolean }>> = {
  left: { dir: 'row', front: true },
  right: { dir: 'row', front: false },
  up: { dir: 'col', front: true },
  down: { dir: 'col', front: false },
}

/** Remove `tabId` from `paneId`; an emptied pane is reclaimed (the root keeps an empty leaf). */
function detachTab(tree: DockTreeNode, paneId: string, tabId: string): DockTreeNode {
  let emptied = false
  const next = mapPane(tree, paneId, (leaf) => {
    leaf.tabs = leaf.tabs.filter(candidate => candidate.id !== tabId)
    if (leaf.active === tabId) leaf.active = leaf.tabs[leaf.tabs.length - 1]?.id ?? null
    if (leaf.tabs.length === 0) emptied = true
  })
  return emptied ? removePaneAt(next, paneId) : next
}

/**
 * Move a tab between any two panes of any two panels (or within one pane),
 * either merging at an index / `'center'` or splitting an edge
 * (`'left' | 'right' | 'up' | 'down'`). The target is a pane id or
 * `{ side }` — the root (first) pane of that side's panel, which is what an
 * edge drop bar on a collapsed / empty panel lands in. The target panel is
 * always opened.
 */
export function moveTabBetweenTrees(
  panels: PanelsMap,
  fromPaneId: string,
  tabId: string,
  target: MoveTarget,
  zoneOrIndex: DropZone | number,
): { panels: PanelsMap; activePane: string } | undefined {
  const fromLoc = findTabLocation(panels, tabId)
  if (fromLoc === undefined) return undefined
  const { side: fromSide, pane: sourcePane, tab } = fromLoc
  const toSide = typeof target === 'string' ? findPanelOfPane(panels, target) : target.side
  if (toSide === undefined) return undefined
  const toPaneId = typeof target === 'string' ? target : firstPane(panels[toSide].tree).id

  const trees = mapPanels(panels, panel => panel.tree)
  let activePane = toPaneId
  const merge = typeof zoneOrIndex === 'number' || zoneOrIndex === 'center'

  if (merge && sourcePane.id === toPaneId) {
    // Same-pane reorder (or a drop back onto its own center).
    if (sourcePane.id !== fromPaneId) return undefined
    const index = typeof zoneOrIndex === 'number' ? zoneOrIndex : -1
    const sourceIndex = sourcePane.tabs.findIndex(t => t.id === tabId)
    const tabs = sourcePane.tabs.filter(t => t.id !== tabId)
    const insertAt = index < 0 || index > sourcePane.tabs.length
      ? tabs.length
      : sourceIndex < index ? index - 1 : index
    tabs.splice(insertAt, 0, tab)
    trees[fromSide] = mapPane(trees[fromSide], sourcePane.id, (leaf) => {
      leaf.tabs = tabs
      leaf.active = tabId
    })
  } else if (merge) {
    const index = typeof zoneOrIndex === 'number' ? zoneOrIndex : -1
    trees[fromSide] = detachTab(trees[fromSide], sourcePane.id, tabId)
    trees[toSide] = mapPane(trees[toSide], toPaneId, (leaf) => {
      const insertAt = index >= 0 && index <= leaf.tabs.length ? index : leaf.tabs.length
      leaf.tabs = [...leaf.tabs.slice(0, insertAt), tab, ...leaf.tabs.slice(insertAt)]
      leaf.active = tab.id
    })
  } else {
    // Split the target first, then detach from the source, so dropping a
    // pane's only tab onto its own edge splits in place instead of losing it.
    const { dir, front } = EDGE_SPLITS[zoneOrIndex as Exclude<DropZone, 'center'>]
    const inserted = insertPaneAt(trees[toSide], toPaneId, dir, tab, front)
    trees[toSide] = inserted.node
    trees[fromSide] = detachTab(trees[fromSide], sourcePane.id, tabId)
    activePane = inserted.leafId
  }

  const next = { ...panels }
  for (const side of PANEL_SIDES) {
    if (trees[side] !== panels[side].tree || side === toSide) {
      next[side] = { ...panels[side], tree: trees[side], ...(side === toSide ? { open: true } : {}) }
    }
  }
  return { panels: next, activePane }
}
