// @vitest-environment jsdom
// Contract: docs/host-contracts.md §9, native slot dispatch and occurrence lifetime.
import { createElement, useEffect, useSyncExternalStore, type ComponentType, type ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import { act } from 'react-dom/test-utils'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { UseSidebarRightTabInfo } from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
import { expect, it, vi } from 'vitest'
import type { Context, SidebarSlotRegisterOptions } from '../src/context-types.ts'
import {
  NativeTabSession, NativeTabSlotHost, registerNativeTabSlots, WorkbenchTabTitle,
} from '../src/client/compat/NativeTabSlotHost.tsx'
import { SidebarRight } from '../src/client/compat/sidebar-right.ts'
import { SidebarRightTabs } from '../src/client/compat/sidebar-right-tabs.ts'
import { TabLifecycleHost, TabPortalSlot } from '../src/client/dock/TabLifecycleHost.tsx'
import { createSidebarStore, floatTab, moveTabToEdge, stateLeafWithTab, togglePanel } from '../src/client/state.ts'
import { setupReactAct } from './test-utils.ts'

setupReactAct()

it('dispatches both keyed slots and keeps the native body alive as DockTree moves it', async () => {
  let seat!: SidebarSlotRegisterOptions
  let Owner!: ComponentType<{ SessionProvider: typeof SessionProvider; renderSlot: typeof renderSlot }>
  const ctx = {
    effect: (callback: () => void) => callback(),
    slots: {
      inject: (_: string, callback: () => void) => callback(),
      register: (options: SidebarSlotRegisterOptions, component: typeof Owner) => {
        if (options.name === 'shell.overlay') { seat = options; Owner = component }
      },
    },
  } as unknown as Context
  const mount = registerNativeTabSlots(ctx)
  const bodySeat = 'sidebar.right.pane.tab'
  const titleSeat = 'sidebar.right.pane.tab.title'
  expect(seat.children).toMatchObject({
    [bodySeat]: { kind: 'keyed', scope: 'session' },
    [titleSeat]: { kind: 'keyed', scope: 'session' },
  })
  const sid = 'mock-slot-session' as SessionId
  const store = createSidebarStore()
  store.setSession(sid)
  const tabs = new SidebarRightTabs()
  tabs.register({ id: 'mock.slot-key', kind: 'mock-slot', title: () => 'Mock label' })
  const right = new SidebarRight(tabs, { openFile: vi.fn(), closeTab: vi.fn() }, store)
  const offMounted = right.observeMounted({ subscribe: () => () => {}, getSnapshot: () => ({ key: sid }) })
  const offLayout = right.observeLayout()
  right.openTab('mock-slot')
  const tab = right.active()!
  const { signal, tabActions } = right.tabDomain.occurrence(sid, tab)
  const release = vi.fn()
  const services = { right, tabs, retainSession: () => ({ ready: Promise.resolve(), release }) }
  const attach = vi.fn()
  const detach = vi.fn()
  const info = vi.fn()

  function Body({ useTabInfo }: { useTabInfo: UseSidebarRightTabInfo }) {
    const value = useTabInfo()
    info(value)
    useEffect(() => {
      attach()
      return detach
    }, [])
    return <button onClick={value.tab.actions.close}>Native body</button>
  }
  function Title({ useTabInfo }: { useTabInfo: UseSidebarRightTabInfo }) {
    return <span data-native-title>{useTabInfo().tab.title}</span>
  }
  function Workbench() {
    const { state } = useSyncExternalStore(listener => store.subscribe(listener), () => store.getSnapshot())
    const leaf = stateLeafWithTab(state!, tab.id)?.leaf
    const row = leaf?.tabs.find(item => item.id === tab.id)
    return <NativeTabSession services={services} sessionId={sid} state={state!}>
      <TabLifecycleHost sessionId={sid} state={state!} renderTab={item => <NativeTabSlotHost tab={item} />}>
        {row && leaf && <div key={leaf.id}>
          <WorkbenchTabTitle tab={row} />
          <TabPortalSlot tabId={row.id} active fallback={() => null} />
        </div>}
      </TabLifecycleHost>
    </NativeTabSession>
  }

  const host = document.createElement('div')
  const root = createRoot(document.createElement('div'))
  try {
    await act(async () => {
      mount.set({ host, content: <Workbench /> })
      root.render(createElement(Owner, { SessionProvider, renderSlot }))
    })
    const body = host.querySelector('button')
    expect(body?.textContent).toBe('Native body')
    expect(host.querySelector('[data-native-title]')?.textContent).toBe('Mock label')
    const loc = stateLeafWithTab(store.getSessionState(sid)!, tab.id)!
    expect(info).toHaveBeenLastCalledWith({
      sidebar: { expanded: true, fullscreen: false },
      panel: { id: loc.leaf.id, isFloating: false },
      tab: { ...tab, address: 'sidebar://mock-slot', visible: true, navigation: { address: 'sidebar://mock-slot', params: undefined, revision: 1 }, signal, actions: tabActions },
    })
    act(() => store.reduce(state => togglePanel(state, loc.side!)))
    expect(info.mock.lastCall?.[0].tab.visible).toBe(false)
    act(() => right.openTab('mock-slot'))
    expect(info.mock.lastCall?.[0].tab.navigation.revision).toBe(2)
    act(() => store.reduce(state => moveTabToEdge(state, loc.leaf.id, tab.id, { side: 'left' }, 'right')))
    const docked = stateLeafWithTab(store.getSessionState(sid)!, tab.id)!
    expect(docked.side).toBe('left')
    expect(info.mock.lastCall?.[0].panel.id).toBe(docked.leaf.id)
    act(() => store.reduce(state => floatTab(state, tab.id)))
    const floated = stateLeafWithTab(store.getSessionState(sid)!, tab.id)!
    expect(info.mock.lastCall?.[0].panel).toEqual({ id: floated.leaf.id, isFloating: true })
    expect(host.querySelector('button')).toBe(body)
    expect(attach).toHaveBeenCalledTimes(1)
    expect(detach).not.toHaveBeenCalled()
    const close = vi.fn()
    right.registerCloseHandler(tab.kind, close)
    act(() => body?.click())
    expect(close).toHaveBeenCalledOnce()
    expect(signal.aborted).toBe(true)
    expect(detach).toHaveBeenCalledOnce()
    expect(host.querySelector('button')).toBeNull()
  } finally {
    act(() => root.unmount())
    offLayout()
    offMounted()
    right.dispose()
  }
  expect(release).toHaveBeenCalledOnce()

  function SessionProvider({ children }: { children: ReactNode }) { return children }
  function renderSlot(name: string, _props: object, { entryKey, hookContext }: {
    entryKey: string
    hookContext: UseSidebarRightTabInfo
  }) {
    expect(entryKey).toBe('mock.slot-key')
    const children = seat.children as Record<string, {
      inject: { hooks: { tabInfo(standard: unknown, context: UseSidebarRightTabInfo): UseSidebarRightTabInfo } }
    }>
    const useTabInfo = children[name]!.inject.hooks.tabInfo({ sessionId: sid }, hookContext)
    return name === titleSeat ? <Title useTabInfo={useTabInfo} /> : <Body useTabInfo={useTabInfo} />
  }
})
