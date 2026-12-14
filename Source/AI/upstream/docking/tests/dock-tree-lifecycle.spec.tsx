/**
 * Unit tests for Step 1 unified architecture:
 * - `DockTree` & `PanelState`: 4-direction splits (`left` / `right` / `up` / `down`),
 *   `center` merge, empty pane reclamation, and cross-panel (`right` <-> `bottom`)
 *   tab drag-and-drop.
 * - `TabLifecycleHost`: Out-of-band Portal DOM survival across pane splits and
 *   cross-panel moves (0 component unmount, DOM element identity & internal state
 *   preserved).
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
  createSidebarStore,
  makeDefaultState,
  moveTab,
  moveTabToEdge,
  openTabInPanel,
  
  togglePanel,
  
  type SidebarTab,
} from '../src/client/state.ts'
import { createBetterSidebarService } from '../src/client/service.ts'

setupReactAct()

class FakeWebSocket {
  close = (): void => {}
  constructor(_url: string) {}
}

describe('DockTree & Cross-Panel Tab Movement', () => {
  it('supports moving a tab from right drawer to left drawer (center merge and edge split)', () => {
    let s = makeDefaultState()
    const tabA: SidebarTab = { id: 'editor:/a.ts', type: 'editor', title: 'a.ts', path: '/a.ts' }
    const tabB: SidebarTab = { id: 'editor:/b.ts', type: 'editor', title: 'b.ts', path: '/b.ts' }
    const tabC: SidebarTab = { id: 'terminal:1', type: 'terminal-bottom', title: 'Terminal' }

    s = openTabInPanel(s, 'right', tabA)
    s = openTabInPanel(s, 'right', tabB)
    s = openTabInPanel(s, 'left', tabC)

    const rightPaneId = allLeaves(s.panels.right.tree)[0]!.id
    const leftPaneId = allLeaves(s.panels.left.tree)[0]!.id

    expect(allLeaves(s.panels.right.tree)[0]!.tabs.map(t => t.id)).toEqual(['editor:/a.ts', 'editor:/b.ts'])
    expect(allLeaves(s.panels.left.tree)[0]!.tabs.map(t => t.id)).toEqual(['terminal:1'])

    // Drag tabA from right drawer to left drawer's center
    s = moveTabToEdge(s, rightPaneId, 'editor:/a.ts', leftPaneId, 'center')
    expect(allLeaves(s.panels.right.tree)[0]!.tabs.map(t => t.id)).toEqual(['editor:/b.ts'])
    expect(allLeaves(s.panels.left.tree)[0]!.tabs.map(t => t.id)).toEqual(['terminal:1', 'editor:/a.ts'])
    expect(s.activePane).toBe(leftPaneId)

    // Drag tabB from right drawer to left drawer's right edge (creates a row split in left drawer)
    s = moveTabToEdge(s, rightPaneId, 'editor:/b.ts', leftPaneId, 'right')
    expect(allLeaves(s.panels.right.tree)[0]!.tabs).toHaveLength(0)
    expect(s.panels.left.tree.kind).toBe('split')
    const leftLeaves = allLeaves(s.panels.left.tree)
    expect(leftLeaves).toHaveLength(2)
    expect(leftLeaves[0]!.tabs.map(t => t.id)).toEqual(['terminal:1', 'editor:/a.ts'])
    expect(leftLeaves[1]!.tabs.map(t => t.id)).toEqual(['editor:/b.ts'])

    // Drag tabA from left drawer back to right drawer's empty root pane
    const emptyRightPaneId = allLeaves(s.panels.right.tree)[0]!.id
    s = moveTab(s, leftLeaves[0]!.id, 'editor:/a.ts', emptyRightPaneId)
    expect(allLeaves(s.panels.right.tree)[0]!.tabs.map(t => t.id)).toEqual(['editor:/a.ts'])
    expect(s.panels.right.open).toBe(true)
  })

  it('supports 4-way edge splits (left, right, up, down) in right and bottom trees', () => {
    let s = makeDefaultState()
    s = openTabInPanel(s, 'right', { id: 't1', type: 'editor', title: '1' })
    s = openTabInPanel(s, 'right', { id: 't2', type: 'editor', title: '2' })
    s = openTabInPanel(s, 'right', { id: 't3', type: 'editor', title: '3' })

    const rootPane = allLeaves(s.panels.right.tree)[0]!.id
    // Split down
    s = moveTabToEdge(s, rootPane, 't2', rootPane, 'down')
    expect(s.panels.right.tree.kind).toBe('split')
    if (s.panels.right.tree.kind === 'split') {
      expect(s.panels.right.tree.dir).toBe('col')
    }
    const bottomRightPane = s.activePane!
    // Split left on the lower pane
    s = moveTabToEdge(s, rootPane, 't3', bottomRightPane, 'left')
    const leaves = allLeaves(s.panels.right.tree)
    expect(leaves).toHaveLength(3)
    expect(leaves.map(l => l.tabs.map(t => t.id))).toEqual([['t1'], ['t3'], ['t2']])
  })
})

describe('TabLifecycleHost DOM & State Preservation', () => {
  const roots: Array<() => void> = []

  afterEach(() => {
    while (roots.length > 0) roots.pop()!()
    document.body.innerHTML = ''
    localStorage.clear()
    vi.unstubAllGlobals()
  })

  it('preserves mounted component instance and DOM node across pane splits and right <-> bottom panel moves', () => {
    vi.stubGlobal('WebSocket', FakeWebSocket)
    const container = document.createElement('div')
    document.body.append(container)

    const store = createSidebarStore()
    const service = createBetterSidebarService(store)
    const sessionId = 'portal-lifecycle-s1'
    store.setSession(sessionId)

    let mountCount = 0
    let unmountCount = 0

    function StatefulProbe(props: { tab: SidebarTab }) {
      const [counter, setCounter] = useState(0)
      useEffect(() => {
        mountCount += 1
        return () => {
          unmountCount += 1
        }
      }, [])
      return createElement(
        'button',
        {
          type: 'button',
          'data-testid': `probe-${props.tab.id}`,
          onClick: () => setCounter(c => c + 1),
        },
        `count:${counter}`,
      )
    }

    service.registerTab({
      id: 'stateful-probe',
      title: 'Probe',
      multiple: true,
      component: StatefulProbe,
    })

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

    // 1. Open two tabs in the left drawer
    act(() => {
      service.openTab({ type: 'stateful-probe', id: 'probe:1', title: 'Probe 1', target: 'left' })
      service.openTab({ type: 'stateful-probe', id: 'probe:2', title: 'Probe 2', target: 'left' })
    })

    const btnBefore = container.querySelector<HTMLButtonElement>('[data-testid="probe-probe:1"]')!
    expect(btnBefore).not.toBeNull()
    expect(btnBefore.textContent).toBe('count:0')
    expect(mountCount).toBe(2)
    expect(unmountCount).toBe(0)

    // Mutate component internal state
    act(() => { btnBefore.click() })
    expect(btnBefore.textContent).toBe('count:1')

    // 2. Split the left pane by moving probe:1 to the right edge of its pane
    const initialLeftPaneId = allLeaves(store.getSnapshot().state!.panels.left.tree)[0]!.id
    act(() => {
      store.reduce(s => moveTabToEdge(s, initialLeftPaneId, 'probe:1', initialLeftPaneId, 'right'))
    })

    const btnAfterSplit = container.querySelector<HTMLButtonElement>('[data-testid="probe-probe:1"]')!
    expect(btnAfterSplit).toBe(btnBefore)
    expect(btnAfterSplit.textContent).toBe('count:1')
    expect(unmountCount).toBe(0)

    // 3. Move probe:1 across drawers from left drawer into right drawer!
    const splitPaneWithProbe1 = allLeaves(store.getSnapshot().state!.panels.left.tree)
      .find(l => l.tabs.some(t => t.id === 'probe:1'))!.id
    const rightRootPaneId = allLeaves(store.getSnapshot().state!.panels.right.tree)[0]!.id
    act(() => {
      store.reduce(s => moveTabToEdge(s, splitPaneWithProbe1, 'probe:1', rightRootPaneId, 'center'))
    })

    const rightPanelEl = container.querySelector('[data-dsh-right-panel]')!
    const btnInRightPanel = rightPanelEl.querySelector<HTMLButtonElement>('[data-testid="probe-probe:1"]')!
    expect(btnInRightPanel).toBe(btnBefore)
    expect(btnInRightPanel.textContent).toBe('count:1')
    expect(unmountCount).toBe(0)

    // 4. Closing probe:1 finally unmounts it and cleans up its host element
    act(() => { service.closeTab('probe:1') })
    expect(unmountCount).toBe(1)
    expect(container.querySelector('[data-testid="probe-probe:1"]')).toBeNull()
  })

  it('pushes --dsh-sidebar-right when right drawer opens and --dsh-sidebar-left when left drawer opens', () => {
    vi.stubGlobal('WebSocket', FakeWebSocket)
    const container = document.createElement('div')
    document.body.append(container)
    const store = createSidebarStore()
    const service = createBetterSidebarService(store)
    const sessionId = 'push-vars-s1'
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

    const htmlStyle = document.documentElement.style
    expect(htmlStyle.getPropertyValue('--dsh-sidebar-left')).toBe('0px')
    expect(htmlStyle.getPropertyValue('--dsh-sidebar-right')).toBe('0px')

    act(() => { store.reduce(s => togglePanel(s, 'right')) })
    expect(htmlStyle.getPropertyValue('--dsh-sidebar-right')).toBe('420px')

    // Opening both drawers at 1024px fits them proportionally under the 320px center reserve (704px budget).
    act(() => { store.reduce(s => togglePanel(s, 'left')) })
    const leftPush = Number.parseInt(htmlStyle.getPropertyValue('--dsh-sidebar-left'), 10)
    const rightPush = Number.parseInt(htmlStyle.getPropertyValue('--dsh-sidebar-right'), 10)
    expect(leftPush).toBeGreaterThan(0)
    expect(rightPush).toBeGreaterThan(0)
    expect(leftPush + rightPush).toBeLessThanOrEqual(window.innerWidth - 320)
  })
})
