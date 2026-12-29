import { useLayoutEffect, useState, useSyncExternalStore, type ReactNode } from 'react'
import { createSnapshotStore, type ObservableSnapshot } from '@deepseek-ai/dsh-client-store'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { ConversationContentInputProps } from '@deepseek-ai/dsh-client-ui-conversation/client'
import type {} from '@deepseek-ai/dsh-client-ui-session/client'
import type { PropsRenderFactories, PropsRenderSlots, PropsRuntime, SessionAreaProps } from '@deepseek-ai/dsh-client-ui-slots'
import type { Context } from '../context-types.ts'
import { t } from './locales.ts'
import { RenderBoundary } from './RenderBoundary.tsx'
import { IconSettingsOutlineRegular, Tooltip } from '@deepseek-ai/dsh-client-ui-primitives'
import { PanelToggle } from './Sidebar.tsx'
import { LayoutPresetMenu } from './sidebar/panel-toggles.tsx'
import {
  activateTab, allStateLeaves, closeTab, ensureCenter, openTabInPanel, patchTab, stateLeafWithTab,
  type SidebarStore,
} from './state.ts'
import css from './sidebar.module.css'
import { createSessionTabRename, SESSION_TAB_TYPE } from './session-tab-rename.ts'

const CONVERSATION = 'better-sidebar.session-workbench.conversation'
export { SESSION_TAB_TYPE } from './session-tab-rename.ts'

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface SlotMap {
    [CONVERSATION]: { kind: 'single'; scope: 'session'; owner: { focused: boolean } }
    'better-sidebar.session.icon': { kind: 'list'; scope: 'root'; inline: true; owner: { sessionId: SessionId; size?: number } }
  }
}

interface RetainedTab {
  ready: Promise<unknown>
  release(): void
}

function SessionConversation({
  useSession, useConversation, useSessions, renderFactorySlot, focused,
}: PropsRuntime<typeof CONVERSATION> & PropsRenderFactories) {
  const session = useSession(value => value)
  const active = useConversation(value => value.activeTargets.size > 0)
  const summaryBlank = useSessions(state => state.byId[session.sessionId]?.blank)
  const blank = !active && !session.running && !session.promptAttempted
    && (session.blank || session.awaitingFirstTurn)
  const hero = blank && (session.openState === 'open' || summaryBlank === true)
  const phase: ConversationContentInputProps['phase'] = blank && session.openState === 'loading' && !hero
    ? 'settling' : hero ? 'hero' : 'active'
  return renderFactorySlot('conversation.content', { variant: focused ? 'main' : 'embedded', phase, hero })
}

export interface CenterMount {
  target: HTMLElement
  rightTarget: HTMLElement
  bodyTarget: HTMLElement
  bodyWidth: number
  bodyHeight: number
  renderConversation(id: string, focused: boolean): ReactNode
  renderSessionIcon?(id: string, fallback: ReactNode): ReactNode
  renderTopRightControls(): ReactNode
  renderInspectorTopRightControls(): ReactNode
}

/**
 * Orca-style workbench host inside DSH's `main` slot:
 * - Left column remains DSH's pure native `ui-sidebar` (Workspaces & Sessions).
 * - Center column (`target`) is the single full 4-way Docking Canvas.
 * - Right column (`rightTarget`) is the collapsible icon-bar Right Inspector.
 */
export function createSessionWorkbench(ctx: Context, tools: SidebarStore) {
  const mount = createSnapshotStore<CenterMount | undefined>(undefined)
  const creation = createSnapshotStore({ busy: false, error: '' })
  const readTools = () => tools.getSnapshot()
  const subscribeTools = (callback: () => void) => tools.subscribe(callback)
  const navigation = ctx.get('uiWorkspace') as {
    selection: ObservableSnapshot<{ sessionId?: SessionId }>
    openSession(id: SessionId): void
    requestSessionRename(id: SessionId, currentTitle: string): void
  }
  const workspaces = (ctx.get('workspaces') as { list: ObservableSnapshot<{
    items: readonly { workspaceId: string; title?: string; path: string; sessionIds: readonly string[] }[]
    archivedSessionIds: readonly string[]
  }> } | undefined)?.list ?? createSnapshotStore({ items: [], archivedSessionIds: [] })
  const workspaceCatalog = {
    getSnapshot: () => workspaces.getSnapshot(),
    subscribe: (listener: () => void) => workspaces.subscribe(listener),
  }
  const sessions = ctx.sessions as typeof ctx.sessions & {
    retain(id: SessionId, options: { source: 'sidebarView' }): RetainedTab
    create(options: { workspaceId?: string; fresh?: boolean }): Promise<SessionId>
  }
  let newTab: { id: SessionId; layoutKey?: string; paneId?: string } | undefined

  function sessionTitle(id: string): string {
    const summary = sessions.list.getSnapshot().byId[id] as { displayTitle?: string; blank?: boolean } | undefined
    if (summary?.blank === true) return t('sideChatNew')
    const raw = summary?.displayTitle
    if (raw === undefined || raw === '' || raw === 'default-workspace') return t('sideChatNew')
    return raw
  }

  const { canRenameTab, renameTab } = createSessionTabRename(sessions.list,
    id => ctx.get('remoteAccess')?.source('session', id, 'session/rename').getSnapshot() === true,
    (id, title) => { navigation.requestSessionRename(id, title) })

  async function create(paneId?: string) {
    if (creation.getSnapshot().busy) return
    const { sessionId } = readTools()
    const selected = navigation.selection.getSnapshot()
    const layoutKey = tools.getWorkspaceKey()
    const member = sessionId === undefined ? undefined : sessions.list.getSnapshot().byId[sessionId]?.parentId ?? sessionId
    const workspace = workspaces.getSnapshot().items.find(item => member !== undefined && item.sessionIds.includes(member))
    creation.set({ busy: true, error: '' })
    try {
      const id = await sessions.create({ workspaceId: workspace?.workspaceId, fresh: true })
      if (navigation.selection.getSnapshot() === selected && mount.getSnapshot() !== undefined) {
        newTab = { id, paneId, layoutKey }
        navigation.openSession(id)
      }
      creation.set({ busy: false, error: '' })
    } catch (error: unknown) {
      creation.set({ busy: false, error: error instanceof Error ? error.message : String(error) })
    }
  }

  function refreshTabs() {
    if (mount.getSnapshot() === undefined) return
    const archived = new Set(workspaces.getSnapshot().archivedSessionIds)
    tools.reduce(state => {
      let next = state
      for (const pane of allStateLeaves(state)) {
        for (const tab of pane.tabs) {
          if (tab.type !== SESSION_TAB_TYPE) continue
          if (archived.has(tab.id)) next = closeTab(next, pane.id, tab.id)
          else {
            const title = sessionTitle(tab.id)
            if (title !== tab.title) next = patchTab(next, tab.id, { title })
          }
        }
      }
      return next
    })
  }

  function selectCurrent(id: string) {
    if (readTools().sessionId !== id || mount.getSnapshot() === undefined) return
    refreshTabs()
    if (workspaces.getSnapshot().archivedSessionIds.includes(id)) return
    const preferPaneId = newTab?.id === id && newTab.layoutKey === tools.getWorkspaceKey() ? newTab.paneId : undefined
    if (newTab?.id === id) newTab = undefined
    tools.reduce(state => {
      const current = ensureCenter(state)
      const loc = stateLeafWithTab(current, id)
      if (loc !== undefined) {
        if (loc.leaf.active === id && current.activePane === loc.leaf.id) return current
        return activateTab(current, loc.leaf.id, id)
      }
      return openTabInPanel(current, 'center', {
        id,
        type: SESSION_TAB_TYPE,
        title: sessionTitle(id),
      }, { preferPaneId })
    })
  }

  function focusConversation() {
    if (mount.getSnapshot() === undefined) return
    const { state } = readTools()
    if (state === undefined) return
    const pane = allStateLeaves(state).find(candidate => candidate.id === state.activePane)
    const tab = pane?.tabs.find(item => item.id === pane.active)
    if (tab?.type === SESSION_TAB_TYPE && navigation.selection.getSnapshot().sessionId !== tab.id) {
      navigation.openSession(tab.id as SessionId)
    }
  }

  function ConversationTab({ id, focused, SessionProvider, renderSlot }: {
    id: string
    focused: boolean
  } & PropsRenderSlots<typeof CONVERSATION>) {
    const [reference, setReference] = useState<RetainedTab>()
    useLayoutEffect(() => {
      const retained = sessions.retain(id as SessionId, { source: 'sidebarView' })
      void retained.ready.catch(() => { /* The native conversation displays the open error. */ })
      setReference(retained)
      return () => retained.release()
    }, [id])
    if (reference === undefined) return null
    return <SessionProvider session={reference as SessionAreaProps['session']}>
      {renderSlot(CONVERSATION, { focused })}
    </SessionProvider>
  }

  function SessionWorkbench({ SessionProvider, renderSlot, renderFactorySlot }:
    PropsRenderSlots<typeof CONVERSATION | 'better-sidebar.session.icon'> & PropsRenderFactories) {
    const [target, setTarget] = useState<HTMLDivElement | null>(null)
    const [rightTarget, setRightTarget] = useState<HTMLDivElement | null>(null)
    const [bodyTarget, setBodyTarget] = useState<HTMLDivElement | null>(null)
    const [bodySize, setBodySize] = useState<{ width: number; height: number }>({ width: 0, height: 0 })
    const { state } = useSyncExternalStore(subscribeTools, readTools)
    const { busy, error } = useSyncExternalStore(creation.subscribe, creation.getSnapshot)
    const tree = state?.panels.center?.tree
    const rightOpen = state?.panels.right.open === true
    const empty = tree === undefined || (tree.kind === 'leaf' && tree.tabs.length === 0)

    useLayoutEffect(() => {
      if (bodyTarget === null) return
      const updateSize = (): void => {
        const rect = bodyTarget.getBoundingClientRect()
        const width = Math.round(rect.width)
        const height = Math.round(rect.height)
        setBodySize(prev => (prev.width === width && prev.height === height ? prev : { width, height }))
      }
      updateSize()
      if (typeof ResizeObserver === 'undefined') return
      const observer = new ResizeObserver(updateSize)
      observer.observe(bodyTarget)
      return () => { observer.disconnect() }
    }, [bodyTarget])

    useLayoutEffect(() => {
      if (target === null || rightTarget === null || bodyTarget === null) return
      mount.set({
        target,
        rightTarget,
        bodyTarget,
        bodyWidth: bodySize.width,
        bodyHeight: bodySize.height,
        renderSessionIcon: (id, fallback) => renderSlot('better-sidebar.session.icon', { sessionId: id as SessionId, size: 16 }, { fallback }),
        renderConversation: (id, focused) => (
          <div className={css.sessionDockedConversation}>
            <RenderBoundary className={css.tabBoundaryError}>
              <ConversationTab id={id} focused={focused} SessionProvider={SessionProvider} renderSlot={renderSlot} />
            </RenderBoundary>
          </div>
        ),
        renderTopRightControls: () => (
          <>
            {error && <span className={css.sessionWorkbenchError} role="alert">{error}</span>}
            <LayoutPresetMenu store={tools} />
            {!rightOpen && <PanelToggle store={tools} side="right" />}
          </>
        ),
        renderInspectorTopRightControls: () => (
          <div className={css.panelToggleBar}>
            <Tooltip label={t('settingsNav')} side="bottom" delayMs={500}>
              <button type="button" className={css.toggleButton} aria-label={t('settingsNav')}
                onClick={() => (ctx.get('settingsShell') as { open(id: string): void }).open('better-sidebar')}>
                <IconSettingsOutlineRegular size={16} />
              </button>
            </Tooltip>
            <PanelToggle store={tools} side="right" />
          </div>
        ),
      })
    }, [target, rightTarget, bodyTarget, bodySize.width, bodySize.height, error, rightOpen, SessionProvider, renderSlot])

    useLayoutEffect(() => () => mount.set(undefined), [])

    return (
      <div className={css.sessionWorkbench} data-dsh-session-workbench="" data-empty={empty || undefined}>
        <div className={css.sessionWorkbenchBody} data-dsh-workbench-body="" ref={setBodyTarget}>
          <div className={css.sessionWorkbenchDock} data-dsh-workbench-center="" ref={setTarget}>
            {empty && (
              <>
                <div className={css.sessionWorkbenchCorner} data-dsh-workbench-corner="">
                  {tree === undefined && (
                    <button
                      type="button"
                      className={css.tabBarPlus}
                      disabled={busy}
                      aria-label={t('sideChatNew')}
                      onClick={() => { void create() }}
                    >
                      +
                    </button>
                  )}
                  {error && <span className={css.sessionWorkbenchError} role="alert">{error}</span>}
                  <LayoutPresetMenu store={tools} />
                  {!rightOpen && <PanelToggle store={tools} side="right" />}
                </div>
                <SessionProvider session={undefined} empty={() => renderFactorySlot('conversation.content', {
                  variant: 'main', phase: 'hero', hero: true,
                })}>{null}</SessionProvider>
              </>
            )}
          </div>
          <div className={css.drawerSlot} data-dsh-drawer-slot="right" ref={setRightTarget} />
        </div>
      </div>
    )
  }

  function register() {
    const desktop = window.matchMedia('(min-width: 768px)')
    let unmount: (() => void) | undefined
    function sync() {
      const sessionWindow = new URLSearchParams(location.search).get('view') === 'session' || window.location.hash === '#heron-ai-view=session'
        || (window as Window & { __HERON_AI_SESSION_VIEW__?: boolean }).__HERON_AI_SESSION_VIEW__
      const nativeDock = window.location.hash === '#heron-ai-view=dock' || window.location.hash === '#heron-ai-view=tab'
      if (!desktop.matches || sessionWindow || nativeDock || tools.getSuspended()) {
        const off = unmount
        unmount = undefined
        off?.()
        return
      }
      unmount ??= ctx.slots.inject('main', () => {
        const offWorkbench = ctx.slots.register({
          name: 'main', key: 'conversation', priority: -10, id: 'better-sidebar.session-workbench',
          children: {
            [CONVERSATION]: { kind: 'single', scope: 'session' },
            'better-sidebar.session.icon': { kind: 'list', scope: 'root', inline: true },
          },
        }, SessionWorkbench)
        const offConversation = ctx.slots.register({ name: CONVERSATION }, SessionConversation)
        return () => { offConversation(); offWorkbench() }
      })
    }
    desktop.addEventListener('change', sync)
    const offTools = tools.subscribe(sync)
    const offSelection = navigation.selection.subscribe(() => {
      const id = navigation.selection.getSnapshot().sessionId
      if (id !== undefined) selectCurrent(id)
    })
    const offTitles = sessions.list.subscribe(refreshTabs)
    const offArchives = workspaces.subscribe(refreshTabs)
    sync()
    return () => {
      offTools()
      offSelection()
      offTitles()
      offArchives()
      desktop.removeEventListener('change', sync)
      unmount?.()
    }
  }
  return { mount, creation, workspaceCatalog, register, create, selectCurrent, focusConversation, canRenameTab, renameTab }
}

export type SessionWorkbenchController = ReturnType<typeof createSessionWorkbench>
