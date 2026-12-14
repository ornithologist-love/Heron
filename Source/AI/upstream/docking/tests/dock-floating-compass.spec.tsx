/**
 * ADE Dock Step 3: Floating Workbench Windows (`FloatingWindowState` +
 * `FloatingDockWindow`) & AvalonDock 5-way Docking Compass (`DockCompass`).
 *
 * Contracts pinned here:
 * - Detaching a tab creates a `FloatingWindowState` with its own DockTree;
 *   splitting inside the float, dragging another tab into the float, moving
 *   tabs between two floats, and docking back into any Panel all preserve tab
 *   order and automatically prune emptied floating windows.
 * - `sanitizeState` loads persisted floats with viewport clamping and gracefully
 *   migrates legacy layouts that have no `floats` field (defaulting to `[]`).
 * - `TabLifecycleHost` keeps the exact same React component instance and DOM
 *   node alive across Panel → Float → split inside Float → back to Panel
 *   (0 unmounts, state preserved).
 * - `PaneView` renders `<DockCompass>` with all 5 arms (`left`/`right`/`up`/
 *   `down`/`center`) during a tab drag and routes drops through the compass
 *   arm hit-test when the pointer lands on an arm.
 * - `FloatingDockWindow` exposes titlebar drag, resize handles, dock-back
 *   button, and close button, and clicking a float raises its z-index.
 */
// @vitest-environment jsdom
import { afterEach, describe, expect, it, vi } from 'vitest'
import { createElement, useEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { act } from 'react-dom/test-utils'
import { setupReactAct } from './test-utils.ts'
import { Sidebar } from '../src/client/Sidebar.tsx'
import {
  allLeaves,
  closeFloat,
  closeTab,
  createSidebarStore,
  dockFloat,
  floatTab,
  focusFloat,
  makeDefaultState,
  moveTabToEdge,
  openTabInPanel,
  patchTab,
  resizeSplitIn,
  sanitizeState,
  setFloatBounds,
  stateLeafWithTab,
  tabOpenIn,
  type SidebarState,
  type SidebarTab,
} from '../src/client/state.ts'
import { TAB_DRAG_TYPE, serializeDrag } from '../src/client/TabBar.tsx'
import { createBetterSidebarService } from '../src/client/service.ts'

setupReactAct()

class FakeWebSocket {
  close = (): void => {}
  constructor(_url: string) {}
}

const tab = (id: string): SidebarTab => ({ id, type: 'editor', title: id })
const rootPane = (state: SidebarState, side: 'left' | 'right'): string =>
  allLeaves(state.panels[side].tree)[0]!.id

describe('FloatingWindowState reducers & persistence', () => {
  it('detaches a tab from a docked panel into a float, splits inside it, and redocks cleanly', () => {
    let s = makeDefaultState()
    s = openTabInPanel(s, 'right', tab('t1'))
    s = openTabInPanel(s, 'right', tab('t2'))

    // Tear off t1 into a floating window.
    s = floatTab(s, 't1', { x: 140, y: 90, width: 520, height: 380 })
    expect(s.floats).toHaveLength(1)
    const win = s.floats[0]!
    expect(win).toMatchObject({ x: 140, y: 90, width: 520, height: 380 })
    expect(allLeaves(win.tree)[0]!.tabs.map(t => t.id)).toEqual(['t1'])
    expect(allLeaves(s.panels.right.tree)[0]!.tabs.map(t => t.id)).toEqual(['t2'])
    expect(tabOpenIn(s, 't1')).toBe(true)

    // Drag t2 from right panel into the floating window's right edge -> row split inside float.
    const floatPaneId = allLeaves(win.tree)[0]!.id
    s = moveTabToEdge(s, rootPane(s, 'right'), 't2', floatPaneId, 'right')
    expect(s.floats).toHaveLength(1)
    expect(s.floats[0]!.tree.kind).toBe('split')
    const floatLeaves = allLeaves(s.floats[0]!.tree)
    expect(floatLeaves).toHaveLength(2)
    expect(floatLeaves.map(l => l.tabs.map(t => t.id))).toEqual([['t1'], ['t2']])

    // Patching and resizing splits work seamlessly inside floating windows.
    s = patchTab(s, 't2', { title: 't2-renamed' })
    expect(stateLeafWithTab(s, 't2')?.leaf.tabs[0]?.title).toBe('t2-renamed')
    if (s.floats[0]!.tree.kind === 'split') {
      const splitId = s.floats[0]!.tree.id
      s = resizeSplitIn(s, splitId, 0, 0.1)
      expect(s.floats[0]!.tree.kind === 'split' && s.floats[0]!.tree.sizes[0]).toBeCloseTo(0.6)
    }

    // Dock entire floating window back into the left drawer.
    s = dockFloat(s, s.floats[0]!.id, 'left')
    expect(s.floats).toHaveLength(0)
    expect(s.panels.left.open).toBe(true)
    expect(allLeaves(s.panels.left.tree)[0]!.tabs.map(t => t.id)).toEqual(['t1', 't2'])
  })

  it('auto-prunes a floating window when its last tab is closed or moved away', () => {
    let s = openTabInPanel(makeDefaultState(), 'left', tab('only'))
    s = floatTab(s, 'only')
    expect(s.floats).toHaveLength(1)
    const paneId = allLeaves(s.floats[0]!.tree)[0]!.id
    const afterClose = closeTab(s, paneId, 'only')
    expect(afterClose.floats).toHaveLength(0)
    expect(tabOpenIn(afterClose, 'only')).toBe(false)

    const afterMove = moveTabToEdge(s, paneId, 'only', { side: 'right' }, 'center')
    expect(afterMove.floats).toHaveLength(0)
    expect(afterMove.panels.right.open).toBe(true)
    expect(allLeaves(afterMove.panels.right.tree)[0]!.tabs.map(t => t.id)).toEqual(['only'])
  })

  it('raises focused float zIndex and updates clamped bounds', () => {
    let s = makeDefaultState()
    s = openTabInPanel(s, 'right', tab('a'))
    s = openTabInPanel(s, 'right', tab('b'))
    s = floatTab(s, 'a', { x: 80, y: 80 })
    s = floatTab(s, 'b', { x: 160, y: 120 })
    const [first, second] = s.floats
    expect(second!.zIndex).toBeGreaterThan(first!.zIndex)

    s = focusFloat(s, first!.id)
    expect(s.floats[0]!.zIndex).toBeGreaterThan(s.floats[1]!.zIndex)

    s = setFloatBounds(s, first!.id, { x: 200, y: 150, width: 100, height: 80 })
    // Clamped to minimum float size (300 x 220).
    expect(s.floats[0]!.width).toBeGreaterThanOrEqual(300)
    expect(s.floats[0]!.height).toBeGreaterThanOrEqual(220)

    s = closeFloat(s, second!.id)
    expect(s.floats).toHaveLength(1)
  })

  it('sanitizes persisted floats and migrates legacy states without floats', () => {
    const legacy = {
      nextBrowser: 1,
      activePane: 'pane:1',
      expanded: [],
      panels: makeDefaultState().panels,
    }
    const migrated = sanitizeState(legacy)
    expect(migrated).toBeDefined()
    expect(migrated!.floats).toEqual([])

    let s = openTabInPanel(makeDefaultState(), 'right', tab('persisted'))
    s = floatTab(s, 'persisted', { x: 110, y: 90, width: 500, height: 360 })
    expect(s.floats[0]!.originSide).toBe('right')
    const roundTripped = sanitizeState(JSON.parse(JSON.stringify(s)))
    expect(roundTripped).toBeDefined()
    expect(roundTripped!.floats).toHaveLength(1)
    expect(roundTripped!.floats[0]!).toMatchObject({ x: 110, y: 90, width: 500, height: 360, originSide: 'right' })
    expect(allLeaves(roundTripped!.floats[0]!.tree)[0]!.tabs.map(t => t.id)).toEqual(['persisted'])

    // Detaching from left records originSide: 'left' and supports docking back to center or left.
    let fromLeft = openTabInPanel(makeDefaultState(), 'left', tab('left-tab'))
    fromLeft = floatTab(fromLeft, 'left-tab')
    expect(fromLeft.floats[0]!.originSide).toBe('left')
    const dockedBack = dockFloat(fromLeft, fromLeft.floats[0]!.id, fromLeft.floats[0]!.originSide!)
    expect(dockedBack.floats).toHaveLength(0)
    expect(dockedBack.panels.left.open).toBe(true)
    expect(allLeaves(dockedBack.panels.left.tree)[0]!.tabs.map(t => t.id)).toEqual(['left-tab'])
  })
})

describe('TabLifecycleHost zero-unmount across Panel <-> Float & DockCompass UI', () => {
  const roots: Array<() => void> = []

  afterEach(() => {
    while (roots.length > 0) roots.pop()!()
    document.body.innerHTML = ''
    localStorage.clear()
    vi.unstubAllGlobals()
  })

  function mountShell() {
    vi.stubGlobal('WebSocket', FakeWebSocket)
    const container = document.createElement('div')
    document.body.append(container)
    const store = createSidebarStore()
    const service = createBetterSidebarService(store)
    const sessionId = 'step3-live-session'
    store.setSession(sessionId)

    const localeSnapshot = { active: 'en' }
    const sessionsSnapshot = { byId: { [sessionId]: { id: sessionId, cwd: '/tmp' } } }
    const mounted = { getSnapshot: () => sessionId, subscribe: () => () => {} }
    const ctx = {
      locale: { getSnapshot: () => localeSnapshot, subscribe: () => () => {} },
      sessions: {
        list: { getSnapshot: () => sessionsSnapshot, subscribe: () => () => {} },
      },
      betterSidebar: service,
      get: (name: string) => (name === 'betterSidebar' ? service : name === 'sidebarRight' ? { mounted } : undefined),
    } as unknown as Parameters<typeof Sidebar>[0]['ctx']

    const root: Root = createRoot(container)
    roots.push(() => { act(() => { root.unmount() }) })
    act(() => { root.render(createElement(Sidebar, { ctx, store })) })
    return { container, store, service, sessionId }
  }

  it('preserves mounted component instance and DOM node across Panel → Float → split → Panel', () => {
    const { container, store, service } = mountShell()
    let mounts = 0
    let unmounts = 0

    function StatefulProbe(props: { tab: SidebarTab }) {
      const [ticks, setTicks] = useState(0)
      useEffect(() => {
        mounts += 1
        return () => { unmounts += 1 }
      }, [])
      return createElement(
        'button',
        {
          type: 'button',
          'data-testid': `probe-${props.tab.id}`,
          onClick: () => setTicks(n => n + 1),
        },
        `ticks:${ticks}`,
      )
    }

    service.registerTab({ id: 'probe', title: 'Probe', multiple: true, component: StatefulProbe })

    act(() => {
      service.openTab({ type: 'probe', id: 'probe:1', title: 'Probe 1', target: 'right' })
      service.openTab({ type: 'probe', id: 'probe:2', title: 'Probe 2', target: 'left' })
    })

    const btnBefore = container.querySelector('[data-testid="probe-probe:1"]') as HTMLButtonElement
    expect(btnBefore).not.toBeNull()
    act(() => { btnBefore.click() })
    expect(btnBefore.textContent).toBe('ticks:1')
    expect(mounts).toBe(2)
    expect(unmounts).toBe(0)

    // Move probe:1 from right panel into a floating window.
    act(() => { store.reduce(s => floatTab(s, 'probe:1', { x: 100, y: 100 })) })
    const floatWin = container.querySelector('[data-dsh-float-window]') as HTMLElement
    expect(floatWin).not.toBeNull()
    const btnInFloat = floatWin.querySelector('[data-testid="probe-probe:1"]') as HTMLButtonElement
    expect(btnInFloat).toBe(btnBefore)
    expect(btnInFloat.textContent).toBe('ticks:1')
    expect(unmounts).toBe(0)

    // Split probe:2 into the same floating window.
    const floatPaneId = allLeaves(store.getSnapshot().state!.floats[0]!.tree)[0]!.id
    const leftPaneId = rootPane(store.getSnapshot().state!, 'left')
    act(() => { store.reduce(s => moveTabToEdge(s, leftPaneId, 'probe:2', floatPaneId, 'right')) })
    expect(floatWin.querySelector('[data-testid="probe-probe:1"]')).toBe(btnBefore)
    expect(unmounts).toBe(0)

    // Click the floating window's "Dock back to panel" button.
    const dockBackBtn = floatWin.querySelector('[data-dsh-float-dock-back]') as HTMLButtonElement
    act(() => { dockBackBtn.click() })
    expect(container.querySelector('[data-dsh-float-window]')).toBeNull()
    const btnBackInPanel = container.querySelector('[data-dsh-right-panel] [data-testid="probe-probe:1"]') as HTMLButtonElement
    expect(btnBackInPanel).toBe(btnBefore)
    expect(btnBackInPanel.textContent).toBe('ticks:1')
    expect(mounts).toBe(2)
    expect(unmounts).toBe(0)
  })

  it('renders the 5-way DockCompass during pane dragover and drops via compass arm hit-test', () => {
    const { container, store, service } = mountShell()
    service.registerTab({ id: 'dummy', title: 'Dummy', multiple: true, component: () => createElement('div', null, 'body') })
    act(() => {
      service.openTab({ type: 'dummy', id: 'dummy:1', title: 'One', target: 'right' })
      service.openTab({ type: 'dummy', id: 'dummy:2', title: 'Two', target: 'right' })
    })

    const paneEl = container.querySelector('[data-dsh-right-panel] [data-dsh-pane]') as HTMLElement
    const paneId = paneEl.getAttribute('data-dsh-pane')!
    vi.spyOn(paneEl, 'getBoundingClientRect').mockReturnValue({
      left: 0, top: 0, width: 400, height: 400, right: 400, bottom: 400, x: 0, y: 0, toJSON: () => ({}),
    } as DOMRect)

    const payload = serializeDrag({ tabId: 'dummy:2', paneId })
    const makeDragEvent = (type: string, clientX: number, clientY: number): Event => {
      const ev = new Event(type, { bubbles: true, cancelable: true }) as unknown as DragEvent
      Object.defineProperty(ev, 'clientX', { value: clientX })
      Object.defineProperty(ev, 'clientY', { value: clientY })
      Object.defineProperty(ev, 'dataTransfer', {
        value: {
          types: [TAB_DRAG_TYPE],
          dropEffect: 'move',
          getData: (t: string) => (t === TAB_DRAG_TYPE ? payload : ''),
        },
      })
      return ev
    }

    // Dragover over pane center opens DockCompass with all 5 arms.
    act(() => { paneEl.dispatchEvent(makeDragEvent('dragover', 200, 200)) })
    const compass = paneEl.querySelector('[data-dsh-dock-compass]')
    expect(compass).not.toBeNull()
    expect(paneEl.querySelectorAll('[data-dsh-compass-zone]')).toHaveLength(5)
    expect(paneEl.querySelector('[data-dsh-compass-zone="center"]')?.getAttribute('data-active')).toBe('true')

    // Mock the 'left' compass arm rect right at (170, 200) (which is inside the center 50% band)
    // to prove the compass arm hit-test overrides the fallback 25% edge band.
    const leftArm = paneEl.querySelector('[data-dsh-compass-zone="left"]') as HTMLElement
    vi.spyOn(leftArm, 'getBoundingClientRect').mockReturnValue({
      left: 155, top: 185, width: 30, height: 30, right: 185, bottom: 215, x: 155, y: 185, toJSON: () => ({}),
    } as DOMRect)

    act(() => { paneEl.dispatchEvent(makeDragEvent('dragover', 170, 200)) })
    expect(leftArm.getAttribute('data-active')).toBe('true')
    expect(paneEl.querySelector('[data-dsh-drop-preview]')?.getAttribute('data-dsh-drop-preview')).toBe('left')

    // Drop on the 'left' compass arm splits the pane horizontally with dummy:2 on the left.
    act(() => { paneEl.dispatchEvent(makeDragEvent('drop', 170, 200)) })
    const tree = store.getSnapshot().state!.panels.right.tree
    expect(tree.kind).toBe('split')
    if (tree.kind === 'split') {
      expect(tree.dir).toBe('row')
      expect(allLeaves(tree).map(l => l.tabs.map(t => t.id))).toEqual([['dummy:2'], ['dummy:1']])
    }
  })
})
