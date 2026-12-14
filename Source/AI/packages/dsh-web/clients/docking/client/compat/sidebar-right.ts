import { createSnapshotStore, type ObservableSnapshot } from '@deepseek-ai/dsh-client-store'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type {
  FloatRect, ISidebarRight, PaneId, SidebarRightCloseHandler, SidebarRightNavigationParams, SidebarRightOpenResourceOptions,
  SidebarRightOpenTab, SidebarRightOpenTabOptions, SidebarRightPlacement, SidebarRightTabActions, SidebarRightTabClaim,
  SidebarRightTabNavigation, SidebarRightTabPlacement, SidebarRightTarget, TabId, TabOccurrence, TabRecord,
} from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
import { resolveAddressPath } from '../address-base.ts'
import { firstPane } from '../dock/dock-tree.ts'
import { NATIVE_TAB_TYPE } from '../dock/layout-persistence.ts'
import { FILE_ADDRESS_PREFIX, parseFileAddress, sessionFileAddress } from '../resource-address.ts'
import type { BetterSidebarService, FileOpenResult } from '../service.ts'
import {
  activeSide, allStateLeaves, closeTab, containerOfPane, DEFAULT_PANEL_SIDE, dockFloat, floatTab,
  openDockTab, openTabInPanel, splitPane, stateLeafWithTab, togglePanel,
  type SidebarLeaf, type SidebarState, type SidebarStore, type SidebarTab,
} from '../state.ts'
import type { SidebarRightTabs } from './sidebar-right-tabs.ts'

// The host augments this map in the preview plugin.
declare module '@deepseek-ai/dsh-client-ui-sidebar-right/client' {
  interface SidebarRightResourceParamsMap {
    file: { readonly line?: number }
  }
}

type DockCommands = Pick<BetterSidebarService, 'openFile' | 'closeTab'> & Partial<Pick<BetterSidebarService, 'openTab'>>

interface OpenRecord {
  readonly tab: TabRecord
  readonly occurrence: TabOccurrence
  readonly lifetime: AbortController
  readonly editorId?: string
}

interface Surface {
  readonly tabs: Map<TabId, OpenRecord>
  layout?: SidebarState
  fullscreen: boolean
}

interface Pane {
  readonly id: PaneId
  readonly host: 'dock' | 'float'
  readonly active?: TabId
  readonly rect?: FloatRect
}

export interface SidebarRightSurfaceSnapshot {
  readonly sessionId: SessionId
  readonly expanded: boolean
  readonly fullscreen: boolean
  readonly activePaneId: PaneId
  readonly panes: readonly Pane[]
  readonly tabs: readonly {
    readonly tab: TabRecord
    readonly paneId: PaneId
    readonly occurrence: TabOccurrence
    readonly renderedByEditor: boolean
  }[]
}

const scheme = 'dsh-resource://'
const activeElement = () => globalThis.document?.activeElement
const dockId = (entry: OpenRecord) => entry.editorId ?? entry.tab.id

function freshId(): string {
  return crypto.randomUUID?.() ?? Array.from(crypto.getRandomValues(new Uint32Array(4)), part => part.toString(36)).join('-')
}

/** Own native occurrences and expose a projection of their placement in BSB's DockTree. */
export class SidebarRight implements ISidebarRight {
  private readonly mountedState = createSnapshotStore<SessionId | undefined>(undefined)
  private readonly inventory = createSnapshotStore<readonly SidebarRightOpenTab[]>([])
  private readonly surfaces = createSnapshotStore<ReadonlyMap<SessionId, SidebarRightSurfaceSnapshot>>(new Map())
  private readonly sessions = new Map<SessionId, Surface>()
  private readonly closeHandlers = new Map<string, SidebarRightCloseHandler>()
  private readonly closing = new Set<TabId>()
  private disposed = false

  readonly mounted: ObservableSnapshot<SessionId | undefined> = this.mountedState
  readonly openTabs: ObservableSnapshot<readonly SidebarRightOpenTab[]> = this.inventory
  readonly surface: ObservableSnapshot<ReadonlyMap<SessionId, SidebarRightSurfaceSnapshot>> = this.surfaces
  readonly tabDomain = {
    occurrence: (sessionId: SessionId, { id }: Pick<TabRecord, 'id'>): TabOccurrence => {
      const occurrence = this.sessions.get(sessionId)?.tabs.get(id)?.occurrence
      if (occurrence === undefined) {
        throw new Error(`sidebarRight: tab "${id}" has no committed occurrence in session "${sessionId}"`)
      }
      return occurrence
    },
  }

  constructor(
    private readonly types: SidebarRightTabs,
    private readonly files: DockCommands,
    private readonly store: SidebarStore,
    private readonly fileBase: (sessionId: SessionId) => string | undefined = () => undefined,
    private readonly pinResource?: (address: string, signal: AbortSignal) => void,
  ) {}

  observeMounted<Key extends string>(
    current: ObservableSnapshot<{ readonly key: Key | undefined }>,
    panelInfo?: ObservableSnapshot<{ readonly activePanelId: string | null }>,
  ): () => void {
    const sync = () => {
      const key = current.getSnapshot().key
      this.mountedState.set(panelInfo?.getSnapshot().activePanelId == null ? key as SessionId | undefined : undefined)
    }
    const offCurrent = current.subscribe(sync)
    const offPanel = panelInfo?.subscribe(sync)
    sync()
    return () => {
      offCurrent()
      offPanel?.()
      this.mountedState.set(undefined)
    }
  }

  observeLayout(): () => void {
    return this.store.subscribe(() => {
      for (const id of this.sessions.keys()) this.sync(id)
    })
  }

  registerCloseHandler(kind: string, handler: SidebarRightCloseHandler): () => void {
    if (this.closeHandlers.has(kind)) throw new Error(`sidebarRight: close handler already registered for ${kind}`)
    this.closeHandlers.set(kind, handler)
    return () => { if (this.closeHandlers.get(kind) === handler) this.closeHandlers.delete(kind) }
  }

  openResource(address: string, options?: SidebarRightOpenResourceOptions): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId !== undefined) this.openResourceIn(sessionId, address, options)
  }

  openResourceIn(sessionId: SessionId, address: string, options: SidebarRightOpenResourceOptions = {}): void {
    if (!address.startsWith(scheme)) throw new Error(`sidebarRight: no registered tab type claims "${address}"`)
    if (address.startsWith(FILE_ADDRESS_PREFIX)) {
      const file = parseFileAddress(address)
      if (file === undefined || file.path === '') return
      if (file.scope === 'session') sessionId = file.sessionId as SessionId
      const path = resolveAddressPath(this.fileBase(sessionId), file.path)
      const line = options.params && 'line' in options.params ? options.params.line : undefined
      if (options.kind === undefined && line === undefined && /\.(?:html?|png|svg)$/i.test(file.path)) {
        const preview = this.types.get('text')
        const resource = file.scope === 'session' ? address : sessionFileAddress(sessionId, path)
        if (preview !== undefined && preview.canOpen?.(resource) !== false) {
          this.place(sessionId, { kind: preview.kind, contentId: resource, title: preview.title(resource) }, options, options.params)
          return
        }
      }
      const replaced = options.destination === undefined && options.replaceTab !== undefined
        ? this.sessions.get(sessionId)?.tabs.get(options.replaceTab) : undefined
      const open = this.files.openFile({ sessionId }, path, undefined, {
        line: typeof line === 'number' ? line : undefined,
        paneId: this.location(sessionId, replaced)?.leaf.id ?? options.paneId,
        destination: options.destination,
        preferNewPane: replaced === undefined && options.preferNewPane,
      })
      const record = (result: FileOpenResult | undefined): void => {
        if (result === undefined || this.disposed || !this.store.tabOpen(sessionId, result.tab.id)) return
        const editor = result.tab
        this.recordFile(sessionId, { kind: 'editor', contentId: address, title: editor.title }, options.params, editor.id)
        if (result.created && replaced !== undefined && dockId(replaced) !== editor.id) this.closeIn(sessionId, replaced.tab.id)
      }
      if (open !== undefined && 'then' in open) void open.then(record)
      else record(open)
      return
    }
    const definition = options.kind === undefined ? this.types.candidates(address)[0] : this.types.get(options.kind)
    if (definition?.canOpen?.(address) === false) return
    const kind = definition?.kind ?? options.kind ?? new URL(address).hostname
    if (kind === '') throw new Error(`sidebarRight: no registered tab type claims "${address}"`)
    this.place(sessionId, { kind, contentId: address, title: definition?.title(address) ?? kind }, options, options.params)
  }

  openTab<K extends string>(kind: K, options?: SidebarRightOpenTabOptions<K>): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId !== undefined) this.openTabIn(sessionId, kind, options)
  }

  openTabIn<K extends string>(sessionId: SessionId, kind: K, options: SidebarRightOpenTabOptions<K> = {}): void {
    const explicit = this.types.explicitTab(kind)
    if (explicit !== undefined) {
      if (!explicit.enabled || this.files.openTab === undefined) return
      const params: unknown = options.params
      const url = params && typeof params === 'object' && 'url' in params && typeof params.url === 'string'
        ? params.url : undefined
      const replaced = options.replaceTab === undefined ? undefined
        : this.sessions.get(sessionId)?.tabs.get(options.replaceTab)
      const paneId = this.location(sessionId, replaced)?.leaf.id ?? options.paneId
      const placement = paneId !== undefined || options.preferNewPane === true
        ? { paneId, preferNewPane: replaced === undefined && options.preferNewPane } : undefined
      // The registered page owns its default landing, just like a file open.
      // A host link must not force content back into the inspector.
      this.files.openTab({ type: explicit.definition.kind, url }, { sessionId }, placement)
      if (replaced !== undefined) this.closeIn(sessionId, replaced.tab.id)
      return
    }
    const definition = this.types.get(kind)
    const address = definition?.multiple ? `sidebar://${kind}/${freshId()}` : `sidebar://${kind}`
    this.place(sessionId, { kind, contentId: address, title: definition?.title(address) ?? kind }, options, options.params)
  }

  close(tabId: TabId): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId !== undefined) this.closeIn(sessionId, tabId)
  }

  closeIn(sessionId: SessionId, tabId: TabId): void {
    const entry = this.sessions.get(sessionId)?.tabs.get(tabId)
    if (entry === undefined || this.closing.has(tabId)) return
    this.closing.add(tabId)
    try {
      this.closeHandlers.get(entry.tab.kind)?.(sessionId, entry.tab)
      if (entry.editorId !== undefined) this.files.closeTab(entry.editorId, { sessionId })
      else this.reduce(sessionId, state => {
        const pane = stateLeafWithTab(state, tabId)?.leaf
        return pane === undefined ? state : closeTab(state, pane.id, tabId)
      })
      this.sync(sessionId)
    } finally {
      this.closing.delete(tabId)
    }
  }

  /** Route BSB's close buttons through the native owner's synchronous cleanup. */
  closeDockTab(id: string, tabId: string): boolean {
    const sessionId = id as SessionId
    const entry = this.sessions.get(sessionId)?.tabs.get(tabId as TabId)
    if (entry === undefined || entry.editorId !== undefined) return false
    this.closeIn(sessionId, entry.tab.id)
    return true
  }

  hide(tabId: TabId): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return
    const loc = this.location(sessionId, this.sessions.get(sessionId)?.tabs.get(tabId))
    if (loc?.floatId !== undefined) this.closeIn(sessionId, tabId)
    else if (loc?.side !== undefined && this.layout(sessionId)?.panels[loc.side].open) {
      this.reduce(sessionId, state => togglePanel(state, loc.side!))
    }
  }

  active(): TabRecord | undefined {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return undefined
    const layout = this.layout(sessionId)
    const pane = layout && this.activePane(layout)
    return this.recordAt(sessionId, pane?.active)?.tab
  }

  isExpanded(): boolean {
    const sessionId = this.mounted.getSnapshot()
    const layout = sessionId === undefined ? undefined : this.layout(sessionId)
    return layout?.panels[activeSide(layout)].open ?? false
  }

  toggleExpanded(): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId !== undefined) this.reduce(sessionId, state => togglePanel(state, activeSide(state)))
  }

  focus(tabId: TabId): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return
    const entry = this.sessions.get(sessionId)?.tabs.get(tabId)
    if (entry === undefined) return
    this.reduce(sessionId, state => {
      const loc = stateLeafWithTab(state, dockId(entry))
      const tab = loc?.leaf.tabs.find(row => row.id === dockId(entry))
      return tab === undefined ? state : openTabInPanel(state, DEFAULT_PANEL_SIDE, tab)
    })
  }

  focusedTarget(element: Element | null | undefined = activeElement()): SidebarRightTarget | undefined {
    const pane = element?.closest<HTMLElement>('[data-dsh-pane]')
    const sessionId = this.mounted.getSnapshot()
    if (!pane?.isConnected || sessionId === undefined || pane.closest('[hidden], [aria-hidden="true"]')) return undefined
    const layout = this.layout(sessionId)
    const id = pane.dataset.dshPane
    if (layout === undefined || id === undefined) return undefined
    return this.target(sessionId, layout, id)
  }

  commandTarget(element: Element | null | undefined = activeElement()): SidebarRightTarget | undefined {
    const focused = this.focusedTarget(element)
    if (focused !== undefined) return focused
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return undefined
    const layout = this.layout(sessionId)
    if (layout === undefined) return undefined
    return this.target(sessionId, layout, this.activePane(layout).id)
  }

  isTargetCurrent(target: SidebarRightTarget): boolean {
    if (target.sessionId !== this.mounted.getSnapshot()) return false
    const layout = this.layout(target.sessionId)
    const next = layout === undefined ? undefined : this.target(target.sessionId, layout, target.paneId)
    return next !== undefined && next.host === target.host && next.tabId === target.tabId
      && next.occurrence === target.occurrence && next.navigationRevision === target.navigationRevision
  }

  openTabFromTarget(kind: string, target: SidebarRightTarget): void {
    if (!this.isTargetCurrent(target)) return
    const tab = target.tabId === undefined ? undefined : this.sessions.get(target.sessionId)?.tabs.get(target.tabId)?.tab
    this.openTabIn(target.sessionId, kind, { paneId: target.paneId, replaceTab: tab?.kind === 'guide' ? tab.id : undefined })
  }

  toggleFullscreen(target: SidebarRightTarget): void {
    if (!this.isTargetCurrent(target) || target.host === 'float') return
    const surface = this.sessions.get(target.sessionId)
    if (surface === undefined) return
    surface.fullscreen = !surface.fullscreen
    this.publish(target.sessionId, surface)
  }

  split(paneId?: PaneId): PaneId | undefined {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return undefined
    let created: PaneId | undefined
    this.reduce(sessionId, state => {
      const pane = paneId === undefined ? this.activePane(state) : allStateLeaves(state).find(leaf => leaf.id === paneId)
      if (pane === undefined || pane.tabs.length === 0) return state
      const next = splitPane({ ...state, activePane: pane.id }, 'row')
      const leaves = new Set(allStateLeaves(state).map(leaf => leaf.id))
      created = allStateLeaves(next).find(leaf => !leaves.has(leaf.id))?.id as PaneId | undefined
      return created === undefined ? state : { ...next, activePane: created }
    })
    return created
  }

  float(tabId: TabId, rect?: FloatRect): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return
    const entry = this.sessions.get(sessionId)?.tabs.get(tabId)
    if (entry === undefined || this.location(sessionId, entry)?.side === undefined) return
    this.reduce(sessionId, state => floatTab(state, dockId(entry), rect))
  }

  dock(paneId: PaneId): void {
    const sessionId = this.mounted.getSnapshot()
    if (sessionId === undefined) return
    this.reduce(sessionId, state => {
      const container = containerOfPane(state, paneId)
      return container?.kind === 'float' ? dockFloat(state, container.floatId, activeSide(state)) : state
    })
  }

  tabsIn(sessionId: SessionId): readonly TabRecord[] {
    return [...this.sessions.get(sessionId)?.tabs.values() ?? []].map(entry => entry.tab)
  }

  forget(sessionId: SessionId): void {
    const surface = this.sessions.get(sessionId)
    if (surface === undefined) return
    this.reduce(sessionId, state => {
      let next = state
      for (const entry of surface.tabs.values()) {
        if (entry.editorId !== undefined) continue
        const pane = stateLeafWithTab(next, entry.tab.id)?.leaf
        if (pane !== undefined) next = closeTab(next, pane.id, entry.tab.id)
      }
      return next
    })
    this.releaseSession(sessionId)
  }

  dispose(): void {
    this.disposed = true
    const sessions = [...this.sessions.values()]
    this.sessions.clear()
    this.closeHandlers.clear()
    for (const surface of sessions) for (const { lifetime } of surface.tabs.values()) lifetime.abort()
    this.mountedState.set(undefined)
    this.inventory.set([])
    this.surfaces.set(new Map())
  }

  private layout(sessionId: SessionId): SidebarState | undefined {
    return this.store.getSessionState(sessionId)
  }

  private reduce(sessionId: SessionId, reducer: (state: SidebarState) => SidebarState): void {
    if (this.store.getSnapshot().sessionId === sessionId) this.store.reduce(reducer)
    else this.store.reduceFor(sessionId, reducer)
    this.sync(sessionId)
  }

  private activePane(state: SidebarState): SidebarLeaf {
    return allStateLeaves(state).find(pane => pane.id === state.activePane) ?? firstPane(state.panels[DEFAULT_PANEL_SIDE].tree)
  }

  private recordAt(sessionId: SessionId, id: string | null | undefined): OpenRecord | undefined {
    if (id == null) return undefined
    const tabs = this.sessions.get(sessionId)?.tabs
    return tabs?.get(id as TabId) ?? [...tabs?.values() ?? []].find(entry => entry.editorId === id)
  }

  private location(sessionId: SessionId, entry: OpenRecord | undefined) {
    const state = this.layout(sessionId)
    return state === undefined || entry === undefined ? undefined : stateLeafWithTab(state, dockId(entry))
  }

  private target(sessionId: SessionId, state: SidebarState, paneId: string): SidebarRightTarget | undefined {
    const pane = allStateLeaves(state).find(leaf => leaf.id === paneId)
    if (pane === undefined) return undefined
    const entry = this.recordAt(sessionId, pane.active)
    return {
      sessionId, paneId: pane.id as PaneId, host: containerOfPane(state, paneId)?.kind === 'float' ? 'float' : 'dock',
      tabId: entry?.tab.id, occurrence: entry?.occurrence,
      navigationRevision: entry?.occurrence.navigation.getSnapshot().revision,
    }
  }

  private ensure(sessionId: SessionId): Surface {
    const existing = this.sessions.get(sessionId)
    if (existing !== undefined) return existing
    const surface: Surface = { fullscreen: false, tabs: new Map() }
    this.sessions.set(sessionId, surface)
    return surface
  }

  private recordFile(sessionId: SessionId, claim: SidebarRightTabClaim, params: SidebarRightNavigationParams, editorId: string): void {
    const surface = this.ensure(sessionId)
    const existing = this.recordAt(sessionId, editorId)
    if (existing !== undefined) this.navigate(existing, claim.contentId, params)
    else {
      const entry = this.createRecord(sessionId, claim, params, editorId)
      surface.tabs.set(entry.tab.id, entry)
      this.publishInventory()
    }
    surface.layout = this.layout(sessionId)
    this.publish(sessionId, surface)
  }

  private place(
    sessionId: SessionId, claim: SidebarRightTabClaim,
    options: SidebarRightPlacement & Pick<SidebarRightOpenResourceOptions, 'destination'>,
    params: SidebarRightNavigationParams,
  ): void {
    this.sync(sessionId)
    const surface = this.ensure(sessionId)
    const existing = [...surface.tabs.values()].find(({ tab, editorId }) =>
      editorId === undefined && tab.kind === claim.kind && tab.contentId === claim.contentId)
    const entry = existing ?? this.createRecord(sessionId, claim, params)
    const replaced = existing === undefined && options.destination === undefined && options.replaceTab !== undefined
      ? surface.tabs.get(options.replaceTab) : undefined
    const row: SidebarTab = { id: entry.tab.id, type: NATIVE_TAB_TYPE, title: entry.tab.title }
    if (replaced !== undefined && replaced.editorId === undefined) {
      this.closeHandlers.get(replaced.tab.kind)?.(sessionId, replaced.tab)
    }

    if (existing !== undefined) this.navigate(entry, claim.contentId, params)
    else surface.tabs.set(entry.tab.id, entry)
    this.reduce(sessionId, state => {
      const replaceLoc = replaced && stateLeafWithTab(state, dockId(replaced))
      const placed = openDockTab(state, row, {
        ...options,
        paneId: replaceLoc?.leaf.id ?? options.paneId,
        preferNewPane: replaceLoc === undefined && options.preferNewPane,
      })
      if (replaced === undefined || replaced.editorId !== undefined) return placed
      const loc = stateLeafWithTab(placed, replaced.tab.id)
      return loc === undefined ? placed : closeTab(placed, loc.leaf.id, replaced.tab.id)
    })
    if (existing === undefined && claim.contentId.startsWith(scheme)) this.pinResource?.(claim.contentId, entry.lifetime.signal)
    if (replaced?.editorId !== undefined) this.closeIn(sessionId, replaced.tab.id)
    if (existing === undefined && this.sessions.get(sessionId)?.tabs.has(entry.tab.id)) this.publishInventory()
  }

  private navigate(entry: OpenRecord, address: string, params: SidebarRightNavigationParams): void {
    const navigation = entry.occurrence.navigation
    navigation.set({ address, params, revision: navigation.getSnapshot().revision + 1 })
  }

  private createRecord(sessionId: SessionId, claim: SidebarRightTabClaim, params: SidebarRightNavigationParams, editorId?: string): OpenRecord {
    const tabId = freshId() as TabId
    const lifetime = new AbortController()
    const navigation = createSnapshotStore<SidebarRightTabNavigation>({ address: claim.contentId, params, revision: 1 })
    let commands: TabOccurrence['commands'] = {}
    const placeFrom = ({ replaceTab, ...options }: SidebarRightTabPlacement): SidebarRightPlacement => ({
      ...options, paneId: options.paneId ?? this.location(sessionId, entry)?.leaf.id as PaneId | undefined,
      replaceTab: replaceTab ? tabId : undefined,
    })
    const tabActions: SidebarRightTabActions = {
      bindCommands: next => {
        if (lifetime.signal.aborted) return () => {}
        const binding = { ...next }
        commands = binding
        const off = () => {
          if (commands === binding) commands = {}
          lifetime.signal.removeEventListener('abort', off)
        }
        lifetime.signal.addEventListener('abort', off, { once: true })
        return off
      },
      openResource: (address, options = {}) => {
        if (!lifetime.signal.aborted) this.openResourceIn(sessionId, address,
          { ...placeFrom(options), destination: options.destination, params: options.params })
      },
      openTab: (kind, options = {}) => {
        if (!lifetime.signal.aborted) this.openTabIn(sessionId, kind, { ...placeFrom(options), params: options.params })
      },
      close: () => { this.closeIn(sessionId, tabId) },
    }
    const occurrence: TabOccurrence = {
      id: freshId() as TabOccurrence['id'], sessionId, tabId, signal: lifetime.signal,
      navigation, tabActions, get commands() { return commands },
    }
    const entry: OpenRecord = { tab: { id: tabId, ...claim }, occurrence, lifetime, editorId }
    return entry
  }

  private sync(sessionId: SessionId): void {
    const surface = this.sessions.get(sessionId)
    if (surface === undefined) return
    const layout = this.layout(sessionId)
    if (surface.layout === layout) return
    if (layout === undefined) {
      this.releaseSession(sessionId)
      return
    }
    surface.layout = layout
    const closed = [...surface.tabs.values()].filter(entry => stateLeafWithTab(layout, dockId(entry)) === undefined)
    for (const entry of closed) surface.tabs.delete(entry.tab.id)
    for (const entry of closed) entry.lifetime.abort()
    if (closed.length > 0) this.publishInventory()
    this.publish(sessionId, surface)
  }

  private releaseSession(sessionId: SessionId): void {
    const surface = this.sessions.get(sessionId)
    if (surface === undefined) return
    this.sessions.delete(sessionId)
    for (const entry of surface.tabs.values()) entry.lifetime.abort()
    this.publishInventory()
    const next = new Map(this.surfaces.getSnapshot())
    next.delete(sessionId)
    this.surfaces.set(next)
  }

  private publishInventory(): void {
    const next = [...this.sessions].flatMap(([sessionId, surface]) => [...surface.tabs.values()].map(({ tab }) =>
      ({ sessionId, tabId: tab.id, kind: tab.kind, contentId: tab.contentId })))
    const previous = this.inventory.getSnapshot()
    if (next.length !== previous.length || next.some((entry, index) => entry.tabId !== previous[index]?.tabId)) this.inventory.set(next)
  }

  private publish(sessionId: SessionId, surface: Surface): void {
    const layout = surface.layout
    if (layout === undefined) return
    const snapshot = new Map(this.surfaces.getSnapshot())
    snapshot.set(sessionId, {
      sessionId, expanded: layout.panels[activeSide(layout)].open, fullscreen: surface.fullscreen,
      activePaneId: this.activePane(layout).id as PaneId,
      panes: allStateLeaves(layout).map(leaf => {
        const container = containerOfPane(layout, leaf.id)
        const float = container?.kind === 'float' ? layout.floats.find(win => win.id === container.floatId) : undefined
        const rect = float && { x: float.x, y: float.y, width: float.width, height: float.height }
        return { id: leaf.id as PaneId, host: float ? 'float' : 'dock', rect, active: this.recordAt(sessionId, leaf.active)?.tab.id }
      }),
      tabs: [...surface.tabs.values()].flatMap(entry => {
        const loc = stateLeafWithTab(layout, dockId(entry))
        return loc === undefined ? [] : [{ tab: entry.tab, occurrence: entry.occurrence, paneId: loc.leaf.id as PaneId,
          renderedByEditor: entry.editorId !== undefined }]
      }),
    })
    this.surfaces.set(snapshot)
  }
}
