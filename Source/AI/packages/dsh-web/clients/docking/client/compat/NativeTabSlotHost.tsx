import { createContext, useContext, useLayoutEffect, useState, useSyncExternalStore, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { createSnapshotStore } from '@deepseek-ai/dsh-client-store'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { PaneId, SidebarRightTabInfo, TabId, UseSidebarRightTabInfo } from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
import type { PropsRenderSlots, RenderOpts, SessionAreaProps, SessionProviderComponent } from '@deepseek-ai/dsh-client-ui-slots'
import type { Context } from '../../context-types.ts'
import { NATIVE_TAB_TYPE } from '../dock/layout-persistence.ts'
import { stateLeafWithTab, type SidebarState, type SidebarTab } from '../state.ts'
import type { SidebarRight } from './sidebar-right.ts'
import type { SidebarRightTabs } from './sidebar-right-tabs.ts'
import { SIDECHAT_CONVERSATION, SidechatConversation } from './SidechatConversation.tsx'
import css from '../sidebar.module.css'

const bodySeat = 'sidebar.right.pane.tab'
const titleSeat = 'sidebar.right.pane.tab.title'

interface NativeSlotOwner {
  SessionProvider: SessionProviderComponent
  renderSlot(
    seat: typeof bodySeat | typeof titleSeat,
    props: Record<string, never>,
    opts: Omit<RenderOpts<string>, 'hookContext'> & { hookContext: UseSidebarRightTabInfo },
  ): ReactNode
}

type WorkbenchSlotOwner = NativeSlotOwner & PropsRenderSlots<typeof SIDECHAT_CONVERSATION>

export interface RetainedSession {
  ready: Promise<unknown>
  release(): void
}

const OwnerContext = createContext<WorkbenchSlotOwner | undefined>(undefined)
const SessionContext = createContext<{
  sessionId: SessionId
  right: SidebarRight
  types: SidebarRightTabs
  state: SidebarState
  reference?: RetainedSession
} | undefined>(undefined)

/** Mount the workbench in the host renderer so its portals share the native slot and Session contexts. */
export function registerNativeTabSlots(ctx: Context, ownsRightSidebar = true) {
  const mount = createSnapshotStore<{ host: HTMLElement; content: ReactNode } | undefined>(undefined)
  const tabInfo = (_standard: unknown, useTabInfo: UseSidebarRightTabInfo) => useTabInfo
  const hooks = { tabInfo }

  function NativeSlotOwner({ renderSlot, SessionProvider }: WorkbenchSlotOwner) {
    const target = useSyncExternalStore(mount.subscribe, mount.getSnapshot)
    if (target === undefined) return null
    return createPortal(
      <OwnerContext.Provider value={{ renderSlot, SessionProvider }}>
        {target.content}
      </OwnerContext.Provider>,
      target.host,
    )
  }

  ctx.effect(() => ctx.slots.inject('shell.overlay', () => ctx.slots.register({
    name: 'shell.overlay',
    id: 'better-sidebar.workbench',
    children: {
      [SIDECHAT_CONVERSATION]: { kind: 'single', scope: 'session' },
      ...(ownsRightSidebar ? {
        [bodySeat]: { kind: 'keyed', scope: 'session', inject: { hooks } },
        [titleSeat]: { kind: 'keyed', scope: 'session', inline: true, inject: { hooks } },
      } : {}),
    },
  }, NativeSlotOwner)), 'better-sidebar: native tab slots')
  ctx.effect(() => ctx.slots.inject(SIDECHAT_CONVERSATION, () => ctx.slots.register({
    name: SIDECHAT_CONVERSATION,
  }, SidechatConversation)), 'better-sidebar: sidechat conversation')
  return mount
}

export function SidechatConversationHost({ reference }: { reference: RetainedSession }) {
  const owner = useContext(OwnerContext)
  if (owner === undefined) return null
  return (
    <owner.SessionProvider session={reference as unknown as SessionAreaProps['session']}>
      {owner.renderSlot(SIDECHAT_CONVERSATION, {})}
    </owner.SessionProvider>
  )
}

export interface NativeTabServices {
  right: SidebarRight
  tabs: SidebarRightTabs
  retainSession(sessionId: SessionId): RetainedSession
}

/** Share one retained Session binding across the bodies and titles in the visible workbench. */
export function NativeTabSession({ services, state, sessionId, children }: {
  services: NativeTabServices
  state: SidebarState
  sessionId: string
  children: ReactNode
}) {
  const id = sessionId as SessionId
  const [session, setSession] = useState<{ id: SessionId; reference: RetainedSession }>()
  useLayoutEffect(() => {
    const reference = services.retainSession(id)
    let current = true
    void reference.ready.then(() => {
      if (current) setSession({ id, reference })
    }, (error: unknown) => {
      if (current) console.error('[dsh-better-sidebar] native tab session failed:', error)
    })
    return () => {
      current = false
      reference.release()
    }
  }, [services, id])
  return (
    <SessionContext.Provider value={{
      sessionId: id, right: services.right, types: services.tabs, state,
      reference: session?.id === id ? session.reference : undefined,
    }}>
      {children}
    </SessionContext.Provider>
  )
}

function NativeTabSlot({ owner, reference, types, right, state, sessionId, tab, title }: {
  owner: NativeSlotOwner
  reference: RetainedSession
  types: SidebarRightTabs
  right: SidebarRight
  state: SidebarState
  sessionId: SessionId
  tab: SidebarTab
  title: boolean
}) {
  const surface = useSyncExternalStore(right.surface.subscribe, () => right.surface.getSnapshot().get(sessionId))
  const entry = surface?.tabs.find(row => row.tab.id === tab.id)
  const loc = stateLeafWithTab(state, tab.id)
  const definitions = useSyncExternalStore(listener => types.subscribe(listener), () => types.entries())
  const mounted = useSyncExternalStore(right.mounted.subscribe, right.mounted.getSnapshot)
  if (entry === undefined || loc === undefined) return title ? tab.title : null
  const { tab: record, occurrence } = entry
  const fullscreen = surface?.fullscreen ?? false
  const panelId = loc.leaf.id as PaneId
  const expanded = loc.container.kind === 'panel' && state.panels[loc.container.side]?.open === true
  const isFloating = loc.floatId !== undefined
  const active = loc.leaf.active ?? loc.leaf.tabs.at(-1)?.id
  const visible = mounted === sessionId && (expanded || isFloating) && (title || active === tab.id)
  const definition = definitions.find(type => type.kind === record.kind)
  function useTabInfo(): SidebarRightTabInfo & { tab: { address: string } } {
    const navigation = useSyncExternalStore(occurrence.navigation.subscribe, occurrence.navigation.getSnapshot)
    return {
      sidebar: { expanded, fullscreen },
      panel: { id: panelId, isFloating },
      tab: { ...record, address: navigation.address, visible, navigation, signal: occurrence.signal, actions: occurrence.tabActions },
    }
  }

  return <owner.SessionProvider session={reference as unknown as SessionAreaProps['session']}>
    {owner.renderSlot(title ? titleSeat : bodySeat, {}, {
      entryKey: definition?.id ?? record.kind, fallback: record.title, hookContext: useTabInfo,
    })}
  </owner.SessionProvider>
}

/** The body is hosted by TabLifecycleHost; the same dispatch renders titles in the tab strip. */
export function NativeTabSlotHost({ tab, title = false }: { tab: SidebarTab; title?: boolean }) {
  const owner = useContext(OwnerContext)
  const session = useContext(SessionContext)
  const content = owner !== undefined && session?.reference !== undefined
    ? <NativeTabSlot owner={owner} {...session} reference={session.reference} tab={tab} title={title} />
    : title ? tab.title : null
  return title ? content : (
    <div className={css.nativeTabHost} data-dsh-native-tab={tab.id as TabId}>{content}</div>
  )
}

export function WorkbenchTabTitle({ tab }: { tab: SidebarTab }) {
  return tab.type === NATIVE_TAB_TYPE ? <NativeTabSlotHost tab={tab} title /> : tab.title
}
