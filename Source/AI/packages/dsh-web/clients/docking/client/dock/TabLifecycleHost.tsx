/**
 * Out-of-band Portal lifecycle manager for open tabs (`TabLifecycleHost`).
 *
 * Why this exists:
 * When a user splits a Pane (`Pane -> Split[Pane1, Pane2]`) or drags a Tab
 * across Panes or between any two Panels, recursive tree
 * rendering changes the React element tree depth/location for that tab. Under
 * standard inline rendering, React unmounts and remounts `<TabContent>`,
 * destroying CodeMirror instances, xterm terminals, scroll positions, and
 * unsaved state.
 *
 * Solution:
 * `TabLifecycleHost` collects all open tabs across every panel's tree at the
 * workbench root, maintains one stable detached `HTMLDivElement` host
 * container per `(sessionId, tab.id)`, and renders `<TabContent>` into that
 * stable container via `createPortal(..., hostEl)` keyed by `${sessionId}:${tab.id}`.
 * Each `<PaneView>` then attaches the tab's `hostEl` into its DOM slot via a
 * layout ref callback (`TabPortalSlot`). When a tab moves across splits, panes,
 * or panels, its React fiber never unmounts!
 */
import { createContext, useContext, useEffect, useLayoutEffect, useMemo, useRef, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import clsx from 'clsx'
import type { SidebarState, SidebarTab } from '../state.ts'
import { allPanes } from './dock-tree.ts'
import { dockedSides, type DockSide } from './panel-state.ts'
import { isSessionOnlyTab } from './layout-persistence.ts'
import css from '../sidebar.module.css'

export interface TabInstanceDescriptor {
  tab: SidebarTab
  paneId: string
  /** Docked panel side when the tab lives in a panel, or `'float'` when floating. */
  side: DockSide | 'float'
  floatId?: string
  active: boolean
  visible: boolean
}

export interface TabHostRegistry {
  /** Return the stable DOM container element for `tabId` in the current session. */
  getHostElement(tabId: string): HTMLDivElement
}

const TabHostRegistryContext = createContext<TabHostRegistry | null>(null)

export function useTabHostRegistry(): TabHostRegistry | null {
  return useContext(TabHostRegistryContext)
}

/** Collect every open tab across all docked panels and floating windows with its visibility. */
export function collectOpenTabs(state: SidebarState): TabInstanceDescriptor[] {
  const out: TabInstanceDescriptor[] = []
  const seen = new Set<string>()
  for (const side of dockedSides(state.panels)) {
    const { open, tree } = state.panels[side]!
    for (const pane of allPanes(tree)) {
      const activeTab = pane.tabs.find(t => t.id === pane.active) ?? pane.tabs[pane.tabs.length - 1]
      for (const tab of pane.tabs) {
        if (seen.has(tab.id)) continue
        seen.add(tab.id)
        const isActive = tab.id === activeTab?.id
        out.push({
          tab,
          paneId: pane.id,
          side,
          active: isActive,
          visible: open && isActive,
        })
      }
    }
  }
  for (const win of state.floats) {
    for (const pane of allPanes(win.tree)) {
      const activeTab = pane.tabs.find(t => t.id === pane.active) ?? pane.tabs[pane.tabs.length - 1]
      for (const tab of pane.tabs) {
        if (seen.has(tab.id)) continue
        seen.add(tab.id)
        const isActive = tab.id === activeTab?.id
        out.push({
          tab,
          paneId: pane.id,
          side: 'float',
          floatId: win.id,
          active: isActive,
          visible: isActive,
        })
      }
    }
  }
  return out
}

export interface TabLifecycleHostProps {
  sessionId: string
  workspaceKey?: string
  state: SidebarState
  renderTab: (tab: SidebarTab, active: boolean, paneId: string, visible: boolean) => ReactNode
  children: ReactNode
}

/**
 * Provides the stable per-tab DOM host registry to descendant `<PaneView>`s
 * and renders all open tabs via React portals at a flat, tree-depth-invariant
 * level so splitting or moving tabs never unmounts their React fibers.
 */
export function TabLifecycleHost(props: TabLifecycleHostProps) {
  const { sessionId, workspaceKey, state, renderTab, children } = props
  const hostsRef = useRef<Map<string, HTMLDivElement>>(new Map())
  const openTabs = useMemo(() => collectOpenTabs(state), [state])
  const keys = useMemo(() => new Map(openTabs.map(({ tab }) => [
    tab.id, workspaceKey !== undefined && !isSessionOnlyTab(tab)
      ? `workspace:${workspaceKey}\u0000${tab.id}` : `session:${sessionId}\u0000${tab.id}`,
  ])), [openTabs, sessionId, workspaceKey])
  const tabKeys = useRef(keys)
  tabKeys.current = keys

  const registry = useMemo<TabHostRegistry>(() => ({
    getHostElement(tabId: string): HTMLDivElement {
      const fallbackScope = workspaceKey === undefined ? `session:${sessionId}` : `workspace:${workspaceKey}`
      const key = tabKeys.current.get(tabId) ?? `${fallbackScope}\u0000${tabId}`
      let el = hostsRef.current.get(key)
      if (el === undefined) {
        el = document.createElement('div')
        el.setAttribute('data-dsh-tab-host', tabId)
        el.style.display = 'flex'
        el.style.flexDirection = 'column'
        el.style.flex = '1'
        el.style.minHeight = '0'
        el.style.minWidth = '0'
        hostsRef.current.set(key, el)
      }
      return el
    },
  }), [sessionId, workspaceKey])

  // Evict closed tabs or previous session's containers so memory never leaks.
  useEffect(() => {
    const activeKeys = new Set(keys.values())
    for (const [key, el] of [...hostsRef.current.entries()]) {
      if (!activeKeys.has(key)) {
        el.remove()
        hostsRef.current.delete(key)
      }
    }
  }, [keys])

  // Clean up all host elements when the shell unmounts.
  useEffect(() => () => {
    for (const el of hostsRef.current.values()) {
      el.remove()
    }
    hostsRef.current.clear()
  }, [])

  return (
    <TabHostRegistryContext.Provider value={registry}>
      {children}
      {openTabs.map(({ tab, active, paneId, visible }) => {
        const hostEl = registry.getHostElement(tab.id)
        return createPortal(
          renderTab(tab, active, paneId, visible),
          hostEl,
          keys.get(tab.id),
        )
      })}
    </TabHostRegistryContext.Provider>
  )
}

/**
 * Slot inside `<PaneView>` that mounts the stable DOM container for `tab.id`.
 * When `registry` is absent (e.g. standalone `<Workbench>` unit tests without
 * `<TabLifecycleHost>`), it falls back to rendering `fallback()` inline.
 */
export function TabPortalSlot(props: {
  tabId: string
  active: boolean
  fallback: () => ReactNode
}) {
  const { tabId, active, fallback } = props
  const registry = useTabHostRegistry()
  const slotRef = useRef<HTMLDivElement | null>(null)

  useLayoutEffect(() => {
    if (registry === null || slotRef.current === null) return
    const hostEl = registry.getHostElement(tabId)
    if (hostEl.parentElement !== slotRef.current) {
      slotRef.current.appendChild(hostEl)
    }
  }, [registry, tabId])

  return (
    <div
      ref={slotRef}
      data-dsh-tab-slot={tabId}
      aria-hidden={!active || undefined}
      {...{ inert: active ? undefined : '' }}
      className={clsx(css.paneTab, css.paneTabSlot)}
    >
      {registry === null ? fallback() : null}
    </div>
  )
}
