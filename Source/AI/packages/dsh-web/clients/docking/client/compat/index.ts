import type { ObservableSnapshot } from '@deepseek-ai/dsh-client-store'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { Context } from '../../context-types.ts'
import type { BetterSidebarService } from '../service.ts'
import { addressBaseOf } from '../address-base.ts'
import { registerNativeTabSlots, type RetainedSession } from './NativeTabSlotHost.tsx'
import type { SidebarStore } from '../state.ts'
import { SidebarRight } from './sidebar-right.ts'
import { SidebarRightTabs } from './sidebar-right-tabs.ts'

const NATIVE_RIGHTBAR = '@deepseek-ai/dsh-client-ui-sidebar-right'

export function createSidebarRightCompatibility(ctx: Context, service: BetterSidebarService, store: SidebarStore) {
  const { manifest } = ctx.modules as Context['modules'] & {
    manifest?: { plugins: readonly { id: string }[] }
  }
  if (manifest?.plugins.some(plugin => plugin.id === NATIVE_RIGHTBAR)) return undefined

  const selection = ctx.get('uiSession') as {
    adapter: { current: ObservableSnapshot<{ key: SessionId | undefined }> }
  }
  const layout = ctx.get('layout') as { panelInfo?: ObservableSnapshot<{ activePanelId: string | null }> } | undefined
  const tabs = new SidebarRightTabs(kind => {
    const tab = service.getTab(kind)
    if (tab?.explicitUrl !== true) return undefined
    const { id, title } = tab
    return { definition: { id, kind, title: () => typeof title === 'function' ? title() : title }, enabled: service.isTabEnabled(kind) }
  }, listener => {
    const offRegistry = service.subscribe(listener)
    let enabled = store.getPrefs().tabsEnabled
    const offPrefs = store.subscribe(() => {
      const next = store.getPrefs().tabsEnabled
      if (next === enabled) return
      enabled = next
      listener()
    })
    return () => { offRegistry(); offPrefs() }
  })
  const sessions = ctx.sessions as typeof ctx.sessions & {
    retain(id: SessionId, options: { source: 'sidebarView' }): RetainedSession
  }
  const resources = ctx.get('resources') as { pin(address: string, signal: AbortSignal): void } | undefined
  const right = new SidebarRight(tabs, service, store, id => addressBaseOf(ctx, id),
    (address, signal) => { resources?.pin(address, signal) })
  ctx.effect(() => right.observeMounted(selection.adapter.current, layout?.panelInfo), 'better-sidebar: mounted session')
  ctx.effect(() => {
    const list = ctx.sessions.list
    let previous = list.getSnapshot().byId
    const offList = list.subscribe(() => {
      const next = list.getSnapshot().byId
      if (next === previous) return
      for (const id of right.surface.getSnapshot().keys()) {
        if (Object.hasOwn(previous, id) && !Object.hasOwn(next, id)) right.forget(id)
      }
      previous = next
    })
    const offStore = right.observeLayout()
    return () => { offStore(); offList(); right.dispose() }
  }, 'better-sidebar: compatibility tab lifecycle')
  return {
    tabs, right, mount: registerNativeTabSlots(ctx),
    retainSession: (id: SessionId) => sessions.retain(id, { source: 'sidebarView' }),
  }
}
