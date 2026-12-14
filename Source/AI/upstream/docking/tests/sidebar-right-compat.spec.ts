// @vitest-environment jsdom
/**
 * DSH right-Sidebar replacement: registry ownership, session binding,
 * editor routing, and deferred tab lifetime are independent of any native seat.
 * Contract: docs/host-contracts.md §9.
 */
import { createSnapshotStore } from '@deepseek-ai/dsh-client-store'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { SidebarRightTabDefinition } from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
import { describe, expect, it, vi } from 'vitest'
import { SidebarRight } from '../src/client/compat/sidebar-right.ts'
import { SidebarRightTabs } from '../src/client/compat/sidebar-right-tabs.ts'
import { createBetterSidebarService } from '../src/client/service.ts'
import { createSidebarStore, stateLeafWithTab, togglePanel } from '../src/client/state.ts'

declare module '@deepseek-ai/dsh-client-ui-sidebar-right/client' {
  interface SidebarRightTabParamsMap {
    'mock-navigation': { readonly url: string }
  }
}

const first = 'mock-first' as SessionId
const second = 'mock-second' as SessionId

function type(id: string, fields: Partial<SidebarRightTabDefinition> = {}): SidebarRightTabDefinition {
  return { id, kind: id, title: () => id, ...fields }
}

function setup(tabs = new SidebarRightTabs()) {
  const current = createSnapshotStore<{ key: SessionId | undefined }>({ key: first })
  const panel = createSnapshotStore<{ activePanelId: string | null }>({ activePanelId: null })
  const openRightbar = vi.fn()
  const store = createSidebarStore()
  store.setSession(first)
  const service = createBetterSidebarService(store, (sessionId, tabId) => right.closeDockTab(sessionId, tabId))
  service.registerTab({ id: 'editor', title: 'Editor', component: () => null, dedupeKey: tab => tab.path })
  const files = { openFile: vi.fn(service.openFile), closeTab: service.closeTab }
  const right = new SidebarRight(tabs, files, store, id => id === second ? '/mock/project' : undefined)
  right.observeLayout()
  const off = right.observeMounted(current, Object.assign(panel, { openRightbar }))
  return { tabs, current, panel, right, files, openRightbar, off, service, store }
}

describe('sidebarRightTabs', () => {
  it('ranks by band, specificity and registration order, with path globs and canOpen vetoes', () => {
    const tabs = new SidebarRightTabs()
    const address = 'dsh-resource://file/session/mock/.NOTES.MD'
    tabs.register(type('plain', { priority: 'fallback', patterns: ['dsh-resource://file/**'] }))
    tabs.register(type('builtin', { priority: 'builtin', patterns: ['dsh-resource://file/**'] }))
    tabs.register(type('extension', { patterns: ['*.{md,txt}'] }))
    tabs.register(type('same-rank', { patterns: ['*.{md,txt}'] }))
    tabs.register(type('specific', { patterns: ['dsh-resource://file/**/.NOTES.MD'] }))
    tabs.register(type('refuses', { patterns: ['dsh-resource://file/**'], canOpen: () => false }))
    expect(tabs.candidates(address).map(entry => entry.id)).toEqual(['specific', 'extension', 'same-rank', 'builtin', 'plain'])
    expect(tabs.candidates('just-a-path.md')).toEqual([])
    expect(tabs.claim(address)).toEqual({ kind: 'specific', contentId: address, title: 'specific' })
    expect(tabs.claim('dsh-resource://other/item', 'plain').kind).toBe('plain')
    expect(() => tabs.claim(address, 'refuses')).toThrow('refuses')
    expect(() => tabs.claim('dsh-resource://other/item')).toThrow('no registered tab type claims')
  })

  it('restores shadowed providers and guide entries, and ignores stale disposers after reload', () => {
    const registry = new SidebarRightTabs()
    const listener = vi.fn()
    const unsubscribe = registry.subscribe(listener)
    const guide = [{ id: 'entry', order: 2, title: () => 'Mock' }]
    registry.register(type('owner', { kind: 'page', priority: 'builtin', guide }))
    const definition = type('replacement', { kind: 'page', guide })
    const release = registry.register(definition)
    expect(registry.entries()).toEqual([definition])
    expect(registry.guide()[0]).toMatchObject({ kind: 'page', providerId: 'replacement' })
    expect(() => registry.register(type('collision', { kind: 'page' }))).toThrow('already registered')
    expect(() => registry.register(type('duplicate-guide', { guide: [...guide, ...guide] }))).toThrow('duplicate guide')
    release()
    expect(registry.get('page')?.id).toBe('owner')
    const releaseAgain = registry.register(definition)
    release()
    expect(registry.get('page')).toBe(definition)
    unsubscribe()
    releaseAgain()
    expect(listener).toHaveBeenCalledTimes(4)
  })
})

describe('sidebarRight', () => {
  // Anchor: docs/host-contracts.md
  it.each(['HTML', 'PNG', 'svg'])('opens %s files in the session document preview and keeps source-line links in the editor', extension => {
    const { right, files, tabs } = setup()
    tabs.register(type('text', { canOpen: address => address.startsWith('dsh-resource://file/session/') }))
    const address = `dsh-resource://file/session/mock-second/reports/example%20page.${extension}`
    right.openResource(address)
    right.openResource(address)
    expect(right.tabsIn(second)).toMatchObject([{ kind: 'text', contentId: address }])
    expect(files.openFile).not.toHaveBeenCalled()

    right.openResource(address, { params: { line: 7 } })
    expect(files.openFile).toHaveBeenCalledWith({ sessionId: second }, `/mock/project/reports/example page.${extension}`,
      undefined, expect.objectContaining({ line: 7 }))
  })

  it('publishes the selected conversation before any tab work and clears it for a global panel', () => {
    const { right, current, panel, off } = setup()
    const listener = vi.fn()
    right.mounted.subscribe(listener)
    expect(right.mounted.getSnapshot()).toBe(first)
    panel.set({ activePanelId: 'mock-settings' })
    expect(right.mounted.getSnapshot()).toBeUndefined()
    current.set({ key: second })
    expect(listener).toHaveBeenCalledTimes(1)
    expect(() => right.openTab('mock-page')).not.toThrow()
    panel.set({ activePanelId: null })
    expect(right.mounted.getSnapshot()).toBe(second)
    off()
    current.set({ key: first })
    expect(right.mounted.getSnapshot()).toBeUndefined()
    expect(listener).toHaveBeenCalledTimes(3)
  })

  it('decodes scoped and absolute files, sends line to BSB and follows editor close', () => {
    const { right, files, openRightbar, store, service, tabs } = setup()
    tabs.register(type('text', { patterns: ['dsh-resource://file/**'] }))
    const scoped = 'dsh-resource://file/session/mock-second/src/a%23b.ts?ignore=1'
    right.openResource(scoped, { params: { line: 7 } })
    right.openResourceIn(first, 'dsh-resource://file/absolute/C:/mock/a%20b.ts')
    right.openResourceIn(first, 'dsh-resource://file/session/mock-first/%xx')
    expect(files.openFile.mock.calls).toHaveLength(2)
    expect(files.openFile).toHaveBeenNthCalledWith(1, { sessionId: second }, '/mock/project/src/a#b.ts', undefined, expect.objectContaining({ line: 7 }))
    expect(files.openFile).toHaveBeenNthCalledWith(2, { sessionId: first }, 'C:/mock/a b.ts', undefined, expect.any(Object))
    right.openResource(scoped, { params: { line: 11 } })
    const editor = stateLeafWithTab(store.getSessionState(second)!, 'editor:/mock/project/src/a#b.ts')?.leaf.tabs[0]
    expect(editor).toMatchObject({ type: 'editor', line: 11 })
    expect(right.tabsIn(second)).toHaveLength(1)
    const row = right.openTabs.getSnapshot().find(item => item.sessionId === first)!
    expect(row).toMatchObject({ kind: 'editor', contentId: 'dsh-resource://file/absolute/C:/mock/a%20b.ts' })
    const { signal } = right.tabDomain.occurrence(first, { id: row.tabId })
    right.focus(row.tabId)
    expect(right.active()?.id).toBe(row.tabId)
    service.closeTab('editor:C:/mock/a b.ts', { sessionId: first })
    expect(signal.aborted).toBe(true)
    expect(right.openTabs.getSnapshot().map(item => item.sessionId)).toEqual([second])
    expect(openRightbar).not.toHaveBeenCalled()
  })

  // Anchor: packages/docking/docs/host-contracts.md
  it('replaces a native occurrence only after the file editor has landed', async () => {
    const { files, right, service } = setup()
    right.openTab('mock-preview')
    const original = right.tabsIn(first)[0]!
    const { signal } = right.tabDomain.occurrence(first, original)
    const missing = 'dsh-resource://file/absolute/mock/missing.txt'
    const rejected = Promise.resolve(undefined)
    files.openFile.mockReturnValueOnce(rejected)
    right.openResource(missing, { replaceTab: original.id })
    await rejected
    expect(right.tabsIn(first)).toEqual([original])
    expect(signal.aborted).toBe(false)

    const address = 'dsh-resource://file/absolute/mock/found.txt'
    let allow!: () => void
    const preflight = new Promise<void>(resolve => { allow = resolve })
    const landed = preflight.then(() => service.openFile({ sessionId: first }, '/mock/found.txt'))
    files.openFile.mockReturnValueOnce(landed)
    right.openResource(address, { replaceTab: original.id })
    expect(right.tabsIn(first)).toEqual([original])
    expect(signal.aborted).toBe(false)
    allow()
    await landed
    expect(right.tabsIn(first)).toMatchObject([{ contentId: address, kind: 'editor' }])
    expect(signal.aborted).toBe(true)
  })

  it('records native intents, preserves occurrence identity on reveal and publishes only membership to openTabs', () => {
    const { right, tabs, openRightbar, files, store } = setup()
    tabs.register(type('mock-view', { patterns: ['dsh-resource://mock/**'] }))
    const inventoryChanged = vi.fn()
    const surfaceChanged = vi.fn()
    right.openTabs.subscribe(inventoryChanged)
    right.surface.subscribe(surfaceChanged)
    const address = 'dsh-resource://mock/item'
    right.openResource(address)
    const tab = right.tabsIn(first)[0]!
    const occurrence = right.tabDomain.occurrence(first, tab)
    const target = right.commandTarget(null)!
    const side = stateLeafWithTab(store.getSessionState(first)!, tab.id)?.side
    if (side === undefined) throw new Error('Expected a docked tab')
    store.reduce(state => togglePanel(state, side))
    right.openResource(address)
    expect(store.getSessionState(first)?.panels[side].open).toBe(true)
    expect(right.openTabs.getSnapshot()).toEqual([{ sessionId: first, tabId: tab.id, kind: 'mock-view', contentId: address }])
    expect(occurrence.navigation.getSnapshot()).toEqual({ revision: 2, address, params: undefined })
    expect(right.isTargetCurrent(target)).toBe(false)
    expect(inventoryChanged).toHaveBeenCalledTimes(1)
    expect(surfaceChanged).toHaveBeenCalledTimes(3)
    expect(right.surface.getSnapshot().get(first)?.tabs[0]).toMatchObject({ occurrence, renderedByEditor: false })
    right.openResourceIn(second, 'dsh-resource://mock-unregistered/item')
    right.openTabIn(second, 'mock-unregistered-page')
    expect(right.tabsIn(second).map(row => row.kind)).toEqual(['mock-unregistered', 'mock-unregistered-page'])
    expect(right.active()).toBe(tab)
    right.dispose()
    expect(occurrence.signal.aborted).toBe(true)
    expect(right.openTabs.getSnapshot()).toEqual([])
    expect(openRightbar).not.toHaveBeenCalled()
    expect(files.openFile).not.toHaveBeenCalled()
  })

  it('runs close cleanup before removal and keeps a tab when cleanup throws', () => {
    const { right, service } = setup()
    right.openTab('mock-page')
    const tab = right.active()!
    const occurrence = right.tabDomain.occurrence(first, tab)
    const handler = vi.fn(() => { throw new Error('mock-cleanup') })
    const off = right.registerCloseHandler('mock-page', handler)
    expect(() => right.registerCloseHandler('mock-page', handler)).toThrow('already registered')
    expect(() => right.closeIn(first, tab.id)).toThrow('mock-cleanup')
    expect(right.active()).toBe(tab)
    expect(occurrence.signal.aborted).toBe(false)
    off()
    const cleanup = vi.fn(() => { expect(right.tabsIn(first)).toContain(tab) })
    right.registerCloseHandler('mock-page', cleanup)
    off()
    service.closeTab(tab.id, { sessionId: first })
    expect(cleanup).toHaveBeenCalledWith(first, tab)
    expect(occurrence.signal.aborted).toBe(true)
    expect(right.openTabs.getSnapshot()).toEqual([])
  })

  it('drives openResource, openTab and close from the occurrence actions', () => {
    const { right, tabs, store } = setup()
    tabs.register(type('mock-resource', { patterns: ['dsh-resource://mock/**'] }))
    right.openTab('mock-page')
    const tab = right.active()!
    const { tabActions, signal } = right.tabDomain.occurrence(first, tab)
    const originalPane = right.commandTarget(null)?.paneId
    right.split()
    tabActions.openResource('dsh-resource://mock/item')
    expect(right.active()?.kind).toBe('mock-resource')
    expect(right.commandTarget(null)?.paneId).toBe(originalPane)
    tabActions.openTab('mock-next', { replaceTab: true })
    expect(right.active()?.kind).toBe('mock-next')
    expect(store.tabOpen(first, tab.id)).toBe(false)
    expect(signal.aborted).toBe(true)
    const next = right.active()!
    right.tabDomain.occurrence(first, next).tabActions.close()
    expect(store.tabOpen(first, next.id)).toBe(false)
  })

  it('retains navigation through split, float, dock and fullscreen commands', () => {
    const { right, tabs } = setup()
    tabs.register(type('mock-navigation', { multiple: true }))
    right.openTab('mock-navigation', { params: { url: 'https://example.test/' } })
    const tab = right.active()!
    const occurrence = right.tabDomain.occurrence(first, tab)
    const pane = right.split()
    expect(pane).toBeDefined()
    right.openTabFromTarget('mock-page', right.commandTarget(null)!)
    expect(right.active()?.kind).toBe('mock-page')
    right.float(tab.id)
    const floated = right.surface.getSnapshot().get(first)?.panes.find(row => row.host === 'float')
    if (floated === undefined) throw new Error('Expected a floating pane')
    right.dock(floated.id)
    expect(right.tabDomain.occurrence(first, tab)).toBe(occurrence)
    expect(occurrence.navigation.getSnapshot().params).toEqual({ url: 'https://example.test/' })
    const target = right.commandTarget(null)!
    right.toggleFullscreen(target)
    expect(right.surface.getSnapshot().get(first)?.fullscreen).toBe(true)
    right.hide(tab.id)
    expect(right.isExpanded()).toBe(false)
  })
})
