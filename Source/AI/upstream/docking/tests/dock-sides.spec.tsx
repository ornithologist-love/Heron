/**
 * ADE Dock: the data-driven Panels (`PANEL_SIDES`). Only the right and bottom
 * edges dock; layouts and opens that still name left / top land right / bottom.
 *
 * Contracts pinned here:
 * - `moveTabBetweenTrees` moves a tab between ANY two sides — center merge,
 *   each edge split, and `{ side }` (the edge drop bar: land in the side's
 *   root pane and open it) — with emptied panes reclaimed in the source.
 * - Persisted layouts from before Step 2 (flat `right*` / `bottom*` fields)
 *   migrate into `panels`; missing sides get a closed empty panel; the store
 *   writes only the `panels` shape back. Tabs persisted in a retired left /
 *   top panel join the right / bottom root pane.
 * - Panel sizes clamp through `PANEL_SIDE_META` (min) and the axis reserve
 *   (max) against the viewport.
 * - `TabLifecycleHost` keeps a tab's component instance and DOM node alive
 *   while it tours the panels.
 * - A tab drag shows an edge drop bar for every collapsed / empty panel;
 *   dropping on it opens that panel with the tab in its root pane.
 */
// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createElement, useEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { act } from 'react-dom/test-utils'
import { setupReactAct } from './test-utils.ts'
import { Sidebar } from '../src/client/Sidebar.tsx'
import {
  PANEL_SIDES,
  PANEL_SIDE_META,
  allLeaves,
  ensureCenter,
  openContentInCenter,
  createSidebarStore,
  makeDefaultState,
  moveTabToEdge,
  openTabInPanel,
  sanitizeState,
  setPanelSize,
  stateLeafWithTab,
  type DropZone,
  type PanelSide,
  type SidebarState,
  type SidebarTab,
} from '../src/client/state.ts'
import { PANEL_AXES, clampPanelSize, moveTabBetweenTrees, panelMaxSize } from '../src/client/dock/panel-state.ts'
import { TAB_DRAG_TYPE, serializeDrag } from '../src/client/TabBar.tsx'
import { createBetterSidebarService } from '../src/client/service.ts'

setupReactAct()

class FakeWebSocket {
  close = (): void => {}
  constructor(_url: string) {}
}

const tab = (id: string): SidebarTab => ({ id, type: 'editor', title: id })
const rootPane = (state: SidebarState, side: PanelSide): string => allLeaves(state.panels[side].tree)[0]!.id
const tabsOf = (state: SidebarState, side: PanelSide): string[][] =>
  allLeaves(state.panels[side].tree).map(leaf => leaf.tabs.map(t => t.id))

/** Every ordered pair of distinct sides. */
const SIDE_PAIRS = PANEL_SIDES.flatMap(from => PANEL_SIDES.filter(to => to !== from).map(to => [from, to] as const))

describe('moveTabBetweenTrees across the sides', () => {
  it.each(SIDE_PAIRS)('%s → %s: center merge opens the target and reclaims nothing else', (from, to) => {
    let s = makeDefaultState()
    s = openTabInPanel(s, from, tab('moved'))
    s = openTabInPanel(s, from, tab('stays'))
    s = openTabInPanel(s, to, tab('host'))
    s = { ...s, panels: { ...s.panels, [to]: { ...s.panels[to], open: false } } }
    const after = moveTabToEdge(s, rootPane(s, from), 'moved', rootPane(s, to), 'center')
    expect(tabsOf(after, from)).toEqual([['stays']])
    expect(tabsOf(after, to)).toEqual([['host', 'moved']])
    expect(after.panels[to].open).toBe(true)
    expect(after.activePane).toBe(rootPane(s, to))
    // Untouched sides keep their exact object identity.
    for (const other of PANEL_SIDES) {
      if (other !== from && other !== to) expect(after.panels[other]).toBe(s.panels[other])
    }
  })

  const EDGES: ReadonlyArray<readonly [Exclude<DropZone, 'center'>, 'row' | 'col', number]> = [
    ['left', 'row', 0],
    ['right', 'row', 1],
    ['up', 'col', 0],
    ['down', 'col', 1],
  ]

  it.each(SIDE_PAIRS)('%s → %s: every edge splits the target pane on the right axis', (from, to) => {
    for (const [zone, dir, index] of EDGES) {
      let s = makeDefaultState()
      s = openTabInPanel(s, from, tab('moved'))
      s = openTabInPanel(s, to, tab('host'))
      const after = moveTabToEdge(s, rootPane(s, from), 'moved', rootPane(s, to), zone)
      const tree = after.panels[to].tree
      expect(tree.kind).toBe('split')
      if (tree.kind !== 'split') continue
      expect(tree.dir).toBe(dir)
      const fresh = tree.children[index]!
      expect(fresh.kind === 'leaf' && fresh.tabs.map(t => t.id)).toEqual(['moved'])
      expect(after.activePane).toBe(fresh.id)
      // The source's only pane emptied: it stays as the root's empty leaf.
      expect(tabsOf(after, from)).toEqual([[]])
    }
  })

  it.each(SIDE_PAIRS)('%s → %s: { side } lands in the root pane of a collapsed, empty panel', (from, to) => {
    let s = makeDefaultState()
    s = openTabInPanel(s, from, tab('moved'))
    expect(s.panels[to].open).toBe(false)
    const outcome = moveTabBetweenTrees(s.panels, rootPane(s, from), 'moved', { side: to }, 'center')
    expect(outcome).toBeDefined()
    expect(outcome!.panels[to].open).toBe(true)
    expect(allLeaves(outcome!.panels[to].tree).map(leaf => leaf.tabs.map(t => t.id))).toEqual([['moved']])
    expect(outcome!.activePane).toBe(rootPane(s, to))
  })

  it('reclaims a split pane emptied by a cross-side move', () => {
    let s = makeDefaultState()
    s = openTabInPanel(s, 'right', tab('a'))
    s = openTabInPanel(s, 'right', tab('b'))
    s = moveTabToEdge(s, rootPane(s, 'right'), 'b', rootPane(s, 'right'), 'down')
    expect(allLeaves(s.panels.right.tree)).toHaveLength(2)
    const lower = allLeaves(s.panels.right.tree)[1]!.id
    s = moveTabToEdge(s, lower, 'b', { side: 'left' }, 'center')
    expect(s.panels.right.tree.kind).toBe('leaf')
    expect(tabsOf(s, 'right')).toEqual([['a']])
    expect(tabsOf(s, 'left')).toEqual([['b']])
  })

  it('rejects an unknown tab or target pane without touching state', () => {
    const s = openTabInPanel(makeDefaultState(), 'left', tab('a'))
    expect(moveTabToEdge(s, rootPane(s, 'left'), 'ghost', { side: 'right' }, 'center')).toBe(s)
    expect(moveTabToEdge(s, rootPane(s, 'left'), 'a', 'pane:ghost', 'center')).toBe(s)
  })
})

describe('persisted state migration', () => {
  const legacy = {
    nextBrowser: 3,
    activePane: 'pane:7',
    expanded: ['/w/src'],
    rightOpen: true,
    rightWidth: 500,
    rightSplits: { kind: 'leaf', id: 'pane:7', active: 'r1', tabs: [tab('r1')] },
    bottomOpen: false,
    bottomHeight: 260,
    bottomSplits: { kind: 'leaf', id: 'pane:8', active: 'b1', tabs: [tab('b1')] },
  }

  it('reads the pre-Step-2 flat right / bottom fields into panels and folds retired bottom into right', () => {
    const s = sanitizeState(legacy)!
    expect(s.panels.right).toMatchObject({ side: 'right', open: true, size: 500 })
    expect(s.panels.left).toMatchObject({ side: 'left', open: false, size: PANEL_SIDE_META.left.defaultSize })
    expect(tabsOf(s, 'right')).toEqual([['r1', 'b1']])
    expect(tabsOf(s, 'left')).toEqual([[]])
    expect(s.activePane).toBe('pane:7')
    expect(s.nextBrowser).toBe(3)
  })

  it('fills a side the old shape never had with a closed empty panel', () => {
    const s = sanitizeState({ ...legacy, rightOpen: undefined, rightWidth: undefined, rightSplits: undefined, bottomSplits: undefined })!
    expect(s.panels.right).toMatchObject({ side: 'right', open: false, size: PANEL_SIDE_META.right.defaultSize })
    expect(tabsOf(s, 'right')).toEqual([[]])
  })

  it('keeps left / right panels and folds retired top / bottom tabs into right', () => {
    const s = sanitizeState({
      nextBrowser: 1, activePane: null, expanded: [],
      panels: {
        right: { open: false, size: 420, tree: { kind: 'leaf', id: 'pane:1', active: 'r1', tabs: [tab('r1')] } },
        left: { open: true, size: 300, tree: { kind: 'leaf', id: 'pane:3', active: 'l1', tabs: [tab('l1')] } },
        bottom: { open: true, size: 220, tree: { kind: 'leaf', id: 'pane:2', active: 'b1', tabs: [tab('b1'), tab('r1')] } },
        top: { open: false, size: 220, tree: { kind: 'leaf', id: 'pane:4', active: 't1', tabs: [tab('t1')] } },
      },
    })!
    expect(Object.keys(s.panels).sort()).toEqual(['left', 'right'])
    // Deduplicates tabs already in right; retired bottom was open, so right opens.
    expect(tabsOf(s, 'right')).toEqual([['r1', 't1', 'b1']])
    expect(s.panels.right.open).toBe(true)
    expect(tabsOf(s, 'left')).toEqual([['l1']])
    expect(s.panels.left.open).toBe(true)
  })

  it('keeps pane ids unique across sides', () => {
    const s = sanitizeState(legacy)!
    const ids = PANEL_SIDES.flatMap(side => allLeaves(s.panels[side].tree).map(leaf => leaf.id))
    expect(new Set(ids).size).toBe(ids.length)
  })

  it('round-trips the new shape and lets a panels entry win over a stale flat field', () => {
    const fresh = openTabInPanel(makeDefaultState(), 'right', tab('r1'))
    const round = sanitizeState(JSON.parse(JSON.stringify(fresh)))!
    expect(round).toEqual(fresh)
    const mixed = sanitizeState({ ...JSON.parse(JSON.stringify(fresh)), rightOpen: false, rightWidth: 999 })!
    expect(mixed.panels.right).toEqual(fresh.panels.right)
  })

  it('writes only the panels shape back to storage', () => {
    const storage = new Map<string, string>([['dsh-sidebar:v1:s1', JSON.stringify(legacy)]])
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => { storage.set(key, value) },
      removeItem: (key: string) => { storage.delete(key) },
    })
    vi.useFakeTimers()
    try {
      const store = createSidebarStore()
      store.setSession('s1')
      store.reduce(s => setPanelSize(s, 'right', 300))
      vi.runAllTimers()
      const written = JSON.parse(storage.get('dsh-sidebar:v1:s1')!) as Record<string, unknown>
      for (const flat of ['rightOpen', 'rightWidth', 'rightSplits', 'bottomOpen', 'bottomHeight', 'bottomSplits']) {
        expect(written).not.toHaveProperty(flat)
      }
      expect(Object.keys(written.panels as object).sort()).toEqual([...PANEL_SIDES].sort())
    } finally {
      vi.useRealTimers()
      vi.unstubAllGlobals()
    }
  })
})

describe('PANEL_SIDE_META drives size clamping', () => {
  const viewport = { width: 1200, height: 800 }

  it.each(PANEL_SIDES)('clamps %s between its META min and the axis reserve', (side) => {
    const meta = PANEL_SIDE_META[side]
    const axis = PANEL_AXES[meta.axis]
    expect(clampPanelSize(side, 1, viewport)).toBe(meta.minSize)
    expect(clampPanelSize(side, 100_000, viewport)).toBe(viewport[axis.viewport] - axis.reserve)
    expect(clampPanelSize(side, meta.minSize + 10.4, viewport)).toBe(meta.minSize + 10)
    expect(clampPanelSize(side, Number.NaN, viewport)).toBe(meta.defaultSize)
    // A viewport smaller than the reserve never caps below the min.
    expect(panelMaxSize(side, { width: 10, height: 10 })).toBe(meta.minSize)
  })

  it('setPanelSize and sanitizeState route through the same clamp', () => {
    vi.stubGlobal('window', Object.assign(window, { innerWidth: 1200, innerHeight: 800 }))
    for (const side of PANEL_SIDES) {
      expect(setPanelSize(makeDefaultState(), side, 100_000).panels[side].size)
        .toBe(clampPanelSize(side, 100_000, { width: 1200, height: 800 }))
      const raw = JSON.parse(JSON.stringify(makeDefaultState()))
      raw.panels[side].size = 1
      expect(sanitizeState(raw)!.panels[side].size).toBe(PANEL_SIDE_META[side].minSize)
    }
  })
})

describe('Sidebar shell across the sides', () => {
  const roots: Array<() => void> = []

  afterEach(() => {
    while (roots.length > 0) roots.pop()!()
    document.body.innerHTML = ''
    localStorage.clear()
    vi.unstubAllGlobals()
  })

  function mount(sessionId: string) {
    vi.stubGlobal('WebSocket', FakeWebSocket)
    const container = document.createElement('div')
    document.body.append(container)
    const store = createSidebarStore()
    const service = createBetterSidebarService(store)
    store.setSession(sessionId)
    const localeSnapshot = { active: 'en' }
    const sessionsSnapshot = { byId: { [sessionId]: { id: sessionId, cwd: '/tmp' } } }
    const mounted = { getSnapshot: () => sessionId, subscribe: () => () => {} }
    const ctx = {
      locale: { subscribe: () => () => {}, getSnapshot: () => localeSnapshot },
      sessions: { list: { subscribe: () => () => {}, getSnapshot: () => sessionsSnapshot } },
      betterSidebar: service,
      get: (name: string) => (name === 'betterSidebar' ? service : name === 'sidebarRight' ? { mounted } : undefined),
    }
    const root: Root = createRoot(container)
    act(() => { root.render(createElement(Sidebar, { ctx: ctx as never, store })) })
    roots.push(() => {
      act(() => { root.unmount() })
      container.remove()
    })
    return { container, store, service }
  }

  it('renders one panel per side and pushes each side through its META variable', () => {
    const { container, store } = mount('four-sides-render')
    for (const side of PANEL_SIDES) {
      expect(container.querySelector(`[data-dsh-panel="${side}"]`)).not.toBeNull()
      expect(document.documentElement.style.getPropertyValue(PANEL_SIDE_META[side].cssVar)).toBe('0px')
    }
    act(() => { store.reduce(s => openTabInPanel(s, 'right', tab('r'))) })
    act(() => { store.reduce(s => openTabInPanel(s, 'left', tab('l'))) })
    expect(document.documentElement.style.getPropertyValue(PANEL_SIDE_META.right.cssVar))
      .toBe(`${PANEL_SIDE_META.right.defaultSize}px`)
    expect(document.documentElement.style.getPropertyValue(PANEL_SIDE_META.left.cssVar))
      .toBe(`${PANEL_SIDE_META.left.defaultSize}px`)
    // Retired sides have no panel and no layout variable.
    expect(container.querySelector('[data-dsh-panel="top"], [data-dsh-panel="bottom"]')).toBeNull()
  })

  it('keeps one component instance and DOM node while a tab tours the panels', () => {
    const { container, store, service } = mount('four-sides-lifecycle')
    let mounts = 0
    let unmounts = 0
    function Probe(props: { tab: SidebarTab }) {
      const [count, setCount] = useState(0)
      useEffect(() => {
        mounts += 1
        return () => { unmounts += 1 }
      }, [])
      return createElement('button', {
        type: 'button',
        'data-testid': `probe-${props.tab.id}`,
        onClick: () => setCount(c => c + 1),
      }, `count:${count}`)
    }
    service.registerTab({ id: 'probe', title: 'Probe', component: Probe })
    // A caller written for the retired bottom drawer still lands in right.
    act(() => { service.openTab({ type: 'probe', id: 'p1', title: 'P1', target: 'bottom' }) })
    expect(container.querySelector('[data-dsh-panel="right"] [data-testid="probe-p1"]')).not.toBeNull()
    const button = container.querySelector<HTMLButtonElement>('[data-testid="probe-p1"]')!
    act(() => { button.click() })
    expect(button.textContent).toBe('count:1')

    const tour: Array<readonly [PanelSide, DropZone]> = [
      ['left', 'center'], ['right', 'down'], ['left', 'left'], ['right', 'center'], ['left', 'up'],
    ]
    for (const [to, zone] of tour) {
      act(() => {
        store.reduce(s => moveTabToEdge(s, stateLeafWithTab(s, 'p1')!.leaf.id, 'p1', { side: to }, zone))
      })
      const panel = container.querySelector(`[data-dsh-panel="${to}"]`)!
      expect(panel.querySelector('[data-testid="probe-p1"]')).toBe(button)
      expect(button.textContent).toBe('count:1')
    }
    expect(mounts).toBe(1)
    expect(unmounts).toBe(0)
    act(() => { service.closeTab('p1') })
    expect(unmounts).toBe(1)
  })

  it('offers edge drop bars for collapsed / empty panels while a tab drags, and drops into the side root', () => {
    const { container, store } = mount('four-sides-edge-drop')
    act(() => { store.reduce(s => openTabInPanel(s, 'left', tab('dragged'))) })
    expect(container.querySelector('[data-dsh-edge-drop]')).toBeNull()

    const payload = serializeDrag({ tabId: 'dragged', paneId: rootPane(store.getSnapshot().state!, 'left') })
    const dataTransfer = {
      types: [TAB_DRAG_TYPE],
      getData: (type: string) => (type === TAB_DRAG_TYPE ? payload : ''),
      setData: () => {},
      dropEffect: 'move',
    }
    const dragEvent = (type: string): Event => Object.assign(new Event(type, { bubbles: true, cancelable: true }), { dataTransfer })
    act(() => { window.dispatchEvent(dragEvent('dragstart')) })
    // Left is open and holds the tab: no bar there. Right is collapsed; top / bottom never dock.
    const bars = [...container.querySelectorAll<HTMLElement>('[data-dsh-edge-drop]')].map(bar => bar.dataset.dshEdgeDrop)
    expect(bars).toEqual(['right'])

    const rightBar = container.querySelector<HTMLElement>('[data-dsh-edge-drop="right"]')!
    act(() => { rightBar.dispatchEvent(dragEvent('drop')) })
    const state = store.getSnapshot().state!
    expect(state.panels.right.open).toBe(true)
    expect(tabsOf(state, 'right')).toEqual([['dragged']])
    expect(tabsOf(state, 'left')).toEqual([[]])
    expect(container.querySelector('[data-dsh-edge-drop]')).toBeNull()
  })

  it('opens content beside conversation in Center on first file click, then stacks subsequent files into that pane', () => {
    let state = ensureCenter(makeDefaultState())
    state = openTabInPanel(state, 'center', { id: 'sess-1', type: 'workspace-conversation', title: 'New session' })
    // First file open: splits right beside the conversation pane.
    state = openContentInCenter(state, { id: 'editor:/a.py', type: 'editor', title: 'a.py', path: '/a.py' })
    const afterFirst = allLeaves(state.panels.center!.tree)
    expect(afterFirst).toHaveLength(2)
    expect(afterFirst[0]!.tabs.map(t => t.id)).toEqual(['sess-1'])
    expect(afterFirst[1]!.tabs.map(t => t.id)).toEqual(['editor:/a.py'])
    expect(state.panels.center!.tree.kind).toBe('split')

    // Second file open: stacks into the existing code pane rather than splitting again.
    state = openContentInCenter(state, { id: 'editor:/b.py', type: 'editor', title: 'b.py', path: '/b.py' })
    const afterSecond = allLeaves(state.panels.center!.tree)
    expect(afterSecond).toHaveLength(2)
    expect(afterSecond[1]!.tabs.map(t => t.id)).toEqual(['editor:/a.py', 'editor:/b.py'])
    expect(afterSecond[1]!.active).toBe('editor:/b.py')

    // Re-opening an already-open file focuses it in place.
    state = openContentInCenter(state, { id: 'editor:/a.py', type: 'editor', title: 'a.py', path: '/a.py' })
    expect(allLeaves(state.panels.center!.tree)[1]!.active).toBe('editor:/a.py')

    // Explicit side open splits a third pane.
    state = openContentInCenter(state, { id: 'editor:/c.py', type: 'editor', title: 'c.py', path: '/c.py' }, { forceSplit: true })
    expect(allLeaves(state.panels.center!.tree)).toHaveLength(3)
  })
})
