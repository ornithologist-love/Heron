/**
 * Pure DockTree data structures and tree surgery operators.
 *
 * A DockTree is a recursive binary/n-ary split tree of panes (`kind: 'leaf'`
 * or `'pane'`) and splits (`kind: 'split'`). Operations are completely pure
 * and decoupled from which Panel side hosts the tree.
 */
import type { SidebarTab } from '../state.ts'

export type SplitDirection = 'row' | 'col'
export type DropZone = 'left' | 'right' | 'up' | 'down' | 'center'

/** A leaf pane holding an ordered list of tabs and its active tab id. */
export interface DockPaneNode {
  kind: 'leaf'
  id: string
  tabs: SidebarTab[]
  active: string | null
}

/** A recursive split dividing space along `dir` with normalized `sizes` summing to 1. */
export interface DockSplitNode {
  kind: 'split'
  id: string
  dir: SplitDirection
  sizes: number[]
  children: DockTreeNode[]
}

export type DockTreeNode = DockPaneNode | DockSplitNode

let nextIdCounter = 0

/** Advance the shared id counter past any persisted numeric suffixes. */
export function seedIdCounter(min: number): void {
  if (min > nextIdCounter) nextIdCounter = min
}

export function getIdCounter(): number {
  return nextIdCounter
}

export function setIdCounter(val: number): void {
  nextIdCounter = val
}

/** Mint a unique node or tab id with the given prefix (`pane`, `split`, `tab`). */
export function uid(prefix: string): string {
  nextIdCounter += 1
  return `${prefix}:${nextIdCounter}`
}

/** Create a fresh empty pane node. */
export function makeEmptyPane(id = uid('pane')): DockPaneNode {
  return { kind: 'leaf', id, tabs: [], active: null }
}

/** All leaf panes of a tree, depth-first. */
export function allPanes(node: DockTreeNode): DockPaneNode[] {
  if (node.kind === 'leaf') return [node]
  return node.children.flatMap(allPanes)
}

/** The first leaf pane of the tree. */
export function firstPane(node: DockTreeNode): DockPaneNode {
  if (node.kind === 'leaf') return node
  return firstPane(node.children[0]!)
}

/** Find a leaf pane by its id. */
export function findPane(node: DockTreeNode, paneId: string): DockPaneNode | undefined {
  if (node.kind === 'leaf') return node.id === paneId ? node : undefined
  for (const child of node.children) {
    const found = findPane(child, paneId)
    if (found !== undefined) return found
  }
  return undefined
}

/** Find the leaf pane containing a tab id, if any. */
export function paneWithTab(node: DockTreeNode, tabId: string): DockPaneNode | undefined {
  if (node.kind === 'leaf') {
    return node.tabs.some(tab => tab.id === tabId) ? node : undefined
  }
  for (const child of node.children) {
    const found = paneWithTab(child, tabId)
    if (found !== undefined) return found
  }
  return undefined
}

/** Walk the tree and apply `visit` to a copy of the leaf pane with `paneId`. */
export function mapPane(
  node: DockTreeNode,
  paneId: string,
  visit: (pane: DockPaneNode) => void,
): DockTreeNode {
  if (node.kind === 'leaf') {
    if (node.id === paneId) {
      const copy: DockPaneNode = { ...node, tabs: [...node.tabs] }
      visit(copy)
      return copy
    }
    return node
  }
  let changed = false
  const children = node.children.map((child) => {
    const next = mapPane(child, paneId, visit)
    if (next !== child) changed = true
    return next
  })
  return changed ? { ...node, sizes: [...node.sizes], children } : node
}

/** Replace a leaf pane with a split of it plus a fresh empty leaf. */
export function splitPaneAt(
  node: DockTreeNode,
  paneId: string,
  dir: SplitDirection,
): DockTreeNode {
  const fresh = makeEmptyPane()
  return mapPane(node, paneId, (leaf) => {
    const target: DockPaneNode = { ...leaf }
    const split: DockSplitNode = {
      kind: 'split',
      id: uid('split'),
      dir,
      sizes: [0.5, 0.5],
      children: [target, fresh],
    }
    Object.assign(leaf, split)
  })
}

/**
 * Split a leaf pane by inserting a fresh leaf holding `tab` beside it.
 * `dir` is `'row'` for left/right or `'col'` for up/down; `front` places the
 * new leaf first (left/up) or second (right/down).
 */
export function insertPaneAt(
  node: DockTreeNode,
  paneId: string,
  dir: SplitDirection,
  tab: SidebarTab,
  front: boolean,
): { node: DockTreeNode; leafId: string } {
  const fresh: DockPaneNode = { kind: 'leaf', id: uid('pane'), tabs: [tab], active: tab.id }
  const leafId = fresh.id
  const next = mapPane(node, paneId, (leaf) => {
    const target: DockPaneNode = { ...leaf }
    const split: DockSplitNode = {
      kind: 'split',
      id: uid('split'),
      dir,
      sizes: [0.5, 0.5],
      children: front ? [fresh, target] : [target, fresh],
    }
    Object.assign(leaf, split)
  })
  return { node: next, leafId }
}

/**
 * Wrap the entire tree root with a fresh leaf holding `tab` on an outer edge
 * (e.g. full-width top/bottom or full-height left/right docking across splits).
 * When the root is an empty leaf, lands `tab` directly in that leaf instead.
 */
export function wrapTreeWithPane(
  node: DockTreeNode,
  dir: SplitDirection,
  tab: SidebarTab,
  front: boolean,
): { node: DockTreeNode; leafId: string } {
  if (node.kind === 'leaf' && node.tabs.length === 0) {
    return { node: { ...node, tabs: [tab], active: tab.id }, leafId: node.id }
  }
  const fresh: DockPaneNode = { kind: 'leaf', id: uid('pane'), tabs: [tab], active: tab.id }
  const split: DockSplitNode = {
    kind: 'split',
    id: uid('split'),
    dir,
    sizes: front ? [0.35, 0.65] : [0.65, 0.35],
    children: front ? [fresh, node] : [node, fresh],
  }
  return { node: split, leafId: fresh.id }
}

/**
 * Remove a leaf pane from the tree. A split left with one child promotes that
 * child; removing the root leaf yields an empty leaf.
 */
export function removePaneAt(node: DockTreeNode, paneId: string): DockTreeNode {
  if (node.kind === 'leaf') {
    return node.id === paneId ? { ...node, tabs: [], active: null } : node
  }
  const keptIndices: number[] = []
  const children: DockTreeNode[] = []
  node.children.forEach((child, idx) => {
    if (!(child.kind === 'leaf' && child.id === paneId)) {
      keptIndices.push(idx)
      children.push(child)
    }
  })
  if (children.length === node.children.length) {
    return {
      ...node,
      sizes: [...node.sizes],
      children: node.children.map(child => removePaneAt(child, paneId)),
    }
  }
  if (children.length === 1) return children[0]!
  const rawSizes = keptIndices.map(i => node.sizes[i] ?? 1)
  const total = rawSizes.reduce((a, b) => a + b, 0) || 1
  return {
    ...node,
    sizes: rawSizes.map(s => s / total),
    children,
  }
}

/** Adjust one split divider: `index` is the left/top child index, `delta` in fractions. */
export function resizeSplitAt(
  node: DockTreeNode,
  splitId: string,
  index: number,
  delta: number,
): DockTreeNode {
  if (node.kind === 'leaf') return node
  if (node.id === splitId) {
    const sizes = [...node.sizes]
    const left = Math.min(0.92, Math.max(0.08, sizes[index]! + delta))
    const right = Math.min(0.92, Math.max(0.08, sizes[index + 1]! - delta))
    sizes[index] = left
    sizes[index + 1] = right
    return { ...node, sizes }
  }
  let changed = false
  const children = node.children.map((child) => {
    const next = resizeSplitAt(child, splitId, index, delta)
    if (next !== child) changed = true
    return next
  })
  return changed ? { ...node, sizes: [...node.sizes], children } : node
}
