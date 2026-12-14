// @vitest-environment jsdom
// Anchor: docs/host-contracts.md
import { createContext, useContext, useSyncExternalStore, type ComponentType, type ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import { act } from 'react-dom/test-utils'
import { afterEach, expect, it, vi } from 'vitest'
import type { Context, SidebarSlotRegisterOptions } from '../src/context-types.ts'
import { api } from '../src/client/api.ts'
import { builtinTabs } from '../src/client/builtins/tabs.tsx'
import { registerNativeTabSlots } from '../src/client/compat/NativeTabSlotHost.tsx'
import { SIDECHAT_CONVERSATION } from '../src/client/compat/SidechatConversation.tsx'
import { collectOpenTabs, TabLifecycleHost, TabPortalSlot } from '../src/client/dock/TabLifecycleHost.tsx'
import { t } from '../src/client/locales.ts'
import { createBetterSidebarService } from '../src/client/service.ts'
import { createSidebarStore, floatTab, moveTabToEdge, stateLeafWithTab } from '../src/client/state.ts'
import { installWorkbenchCloseShortcut } from '../src/client/workbench-close-shortcut.ts'
import { setupReactAct } from './test-utils.ts'

setupReactAct()
afterEach(() => { vi.restoreAllMocks() })

const parent = 'test-parent'
const historical = 'test-history'
const newChild = 'test-new-child'
const forked = 'test-fork'

it('renders a child Session in the native factory and releases it on history switch and Ctrl+W', async () => {
  const store = createSidebarStore()
  store.setPrefs({ ...store.getPrefs(), pluginSettings: { sidechat: { tabs: 'single' } } })
  store.setSession(parent)
  const service = createBetterSidebarService(store)
  const slots = new Map<string, unknown>()
  const release = vi.fn()
  const renameSession = vi.fn(async () => ({}))
  const retain = vi.fn((sessionId: string) => ({
    sessionId, ready: Promise.resolve(), release: () => release(sessionId), session: { rename: renameSession },
  }))
  const fork = vi.fn(async () => forked)
  const openSession = vi.fn()
  const unarchiveSession = vi.fn(async () => {})
  const start = vi.spyOn(api, 'sidechatStart').mockResolvedValue({ childId: newChild })
  const dispose = vi.spyOn(api, 'sidechatDispose').mockResolvedValue({ accepted: true })
  const ctx = {
    get: (key: string) => ({
      betterSidebar: service,
      uiWorkspace: { openSession, unarchiveSession },
      workspaces: { list: { getSnapshot: () => ({ archivedSessionIds: [historical] }) } },
    })[key],
    sessions: {
      retain, fork,
      list: {
        subscribe: () => () => {},
        getSnapshot: vi.fn().mockReturnValue({ byId: {
          [historical]: { id: historical, origin: 'subagent', parentId: parent, displayTitle: 'Side: History' },
        } }),
      },
    },
    effect: (callback: () => void) => callback(),
    slots: {
      inject: (_: string, callback: () => void) => callback(),
      register: ({ name }: SidebarSlotRegisterOptions, component: unknown) => { slots.set(name, component) },
    },
  } as unknown as Context
  const mount = registerNativeTabSlots(ctx)
  const descriptor = builtinTabs(ctx).find(tab => tab.id === 'sidechat')!
  const Component = descriptor.component!
  service.registerTab(descriptor)
  service.openTab({ type: 'sidechat', meta: { threadId: historical }, target: 'right' })
  const tab = collectOpenTabs(store.getSnapshot().state!).find(row => row.tab.type === 'sidechat')!.tab

  const Session = createContext('')
  function SessionProvider({ session, children }: {
    session: ReturnType<typeof retain>; children: ReactNode
  }) {
    return <Session.Provider value={session.sessionId}>{children}</Session.Provider>
  }
  const renderChat = vi.fn(() => <input aria-label="Mock native composer" />)
  const renderFactorySlot = vi.fn((_, props, options) => {
    const Views = options.slots.views as ComponentType<{ renderSlot: typeof renderChat; hideInheritedSeed: boolean }>
    return <Views renderSlot={renderChat} hideInheritedSeed={props.hideInheritedSeed} />
  })
  function Content() {
    const sessionId = useContext(Session)
    const Conversation = slots.get(SIDECHAT_CONVERSATION) as ComponentType<object>
    return <div data-conversation-session={sessionId}>
      <Conversation {...{
        useSession: () => ({ sessionId, blank: true, openState: 'open' }),
        useSessions: (select: (snapshot: { byId: Record<string, { blank: boolean }> }) => unknown) =>
          select({ byId: { [sessionId]: { blank: true } } }),
        useConversation: (select: (value: object) => unknown) => select({ activeTargets: new Set() }),
        renderFactorySlot,
      }} />
    </div>
  }
  const renderSlot = (name: string) => name === SIDECHAT_CONVERSATION ? <Content /> : null
  const Owner = slots.get('shell.overlay') as ComponentType<{ SessionProvider: typeof SessionProvider; renderSlot: typeof renderSlot }>
  function Workbench() {
    const { state } = useSyncExternalStore(listener => store.subscribe(listener), () => store.getSnapshot())
    const pane = stateLeafWithTab(state!, tab.id)?.leaf.id
    return <div data-dsh-panel-host="">
      <TabLifecycleHost sessionId={parent} state={state!}
        renderTab={(item, _active, _pane, visible) => item.type === 'sidechat'
          ? <Component {...{ ctx, store, tab: item, visible, scope: { sessionId: parent } }} />
          : null}>
        {pane !== undefined && <div data-dsh-panel="right"><div data-dsh-pane={pane} key={pane}>
          <TabPortalSlot tabId={tab.id} active fallback={() => null} />
        </div></div>}
      </TabLifecycleHost>
    </div>
  }
  const host = document.body.appendChild(document.createElement('div'))
  const mountRoot = document.body.appendChild(document.createElement('div'))
  const root = createRoot(mountRoot)
  const keys = installWorkbenchCloseShortcut(host, service)
  const composer = () => host.querySelector<HTMLInputElement>('[aria-label="Mock native composer"]')!
  const conversation = () => host.querySelector<HTMLElement>('[data-conversation-session]')?.dataset.conversationSession
  const action = (name: string) => [...host.querySelectorAll('button')].find(button => button.ariaLabel === name)!
  try {
    await act(async () => {
      mount.set({ host, content: <Workbench /> })
      root.render(<Owner SessionProvider={SessionProvider} renderSlot={renderSlot} />)
    })
    expect(conversation()).toBe(historical)
    expect(retain).toHaveBeenCalledWith(historical, { source: 'sidebarView', sidechat: true })
    expect(renderFactorySlot).toHaveBeenCalledWith('conversation.content',
      { variant: 'embedded', phase: 'hero', hero: true, hideInheritedSeed: true }, expect.any(Object))
    expect(renderChat).toHaveBeenCalledWith('conversation.session', { view: 'chat', hideInheritedSeed: true })

    await act(async () => action(t('sideChatNew')).click())
    expect(start).toHaveBeenCalledExactlyOnceWith(parent)
    expect(conversation()).toBe(newChild)
    expect(release.mock.calls).toEqual([[historical]])

    const input = composer()
    const loc = stateLeafWithTab(store.getSnapshot().state!, tab.id)!
    act(() => store.reduce(state => moveTabToEdge(state, loc.leaf.id, tab.id, { side: 'left' }, 'right')))
    act(() => store.reduce(state => floatTab(state, tab.id)))
    expect(composer()).toBe(input)
    expect(retain).toHaveBeenCalledTimes(2)

    await act(async () => { action(t('sideChatThreads')).click() })
    await act(async () => {
      const items = [...document.querySelectorAll<HTMLElement>('[role="menuitem"], [role="menuitemradio"]')]
      items.find(item => item.textContent?.includes('History'))!.click()
    })
    expect(unarchiveSession).toHaveBeenCalledExactlyOnceWith(historical)
    expect(conversation()).toBe(historical)
    expect(release.mock.calls).toEqual([[historical], [newChild]])

    await act(async () => { action(t('rename')).click() })
    const renameInput = host.querySelector<HTMLInputElement>(`input[aria-label="${t('rename')}"]`)!
    expect(renameInput).not.toBeNull()
    await act(async () => {
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
      setter.call(renameInput, 'Check water build')
      renameInput.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () => {
      renameInput.closest('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
    })
    expect(renameSession).toHaveBeenCalledExactlyOnceWith('Side: Check water build')

    await act(async () => action(t('sideChatSave')).click())
    expect(fork).toHaveBeenCalledExactlyOnceWith({ sessionId: historical })
    expect(openSession).toHaveBeenCalledExactlyOnceWith(forked)

    act(() => {
      composer().focus()
      composer().dispatchEvent(new KeyboardEvent('keydown', { code: 'KeyW', ctrlKey: true, bubbles: true, cancelable: true }))
    })
    expect(conversation()).toBeUndefined()
    expect(release.mock.calls).toEqual([[historical], [newChild], [historical]])
    expect(dispose).toHaveBeenCalledExactlyOnceWith(historical)
  } finally {
    keys.dispose()
    act(() => root.unmount())
    host.remove()
  }
})
