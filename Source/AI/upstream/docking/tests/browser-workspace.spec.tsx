/** Workspace content instances survive conversation changes; closing a tab releases its native page. */
// Anchor: docs/external-plugin-guide.md
// @vitest-environment jsdom
import * as React from 'react'
import type { BrowserPage } from '../../browser/src/client/browser-page.ts'
import { it, expect, vi } from 'vitest'
import { createSidebarStore, ensureCenter, allStateLeaves, openTabInPanel, stateLeafWithTab, floatTab, updatePanel } from '../src/client/state.ts'
import { createBetterSidebarService } from '../src/client/service.ts'
import { SidebarRight } from '../src/client/compat/sidebar-right.ts'
import { SidebarRightTabs } from '../src/client/compat/sidebar-right-tabs.ts'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import type { PaneId } from '@deepseek-ai/dsh-client-ui-sidebar-right/client'
declare module '@deepseek-ai/dsh-client-ui-sidebar-right/client' {
  interface SidebarRightTabParamsMap {
    browser: { readonly url: string }
  }
}
import { apply } from '../../browser/src/client/plugin.tsx'
import type { TabComponentProps } from '../src/client/service.ts'
const { bridge } = vi.hoisted(() => ({ bridge: { send: vi.fn(), subscribe: vi.fn(() => () => {}) } }))
vi.mock('../../browser/src/client/bridge.ts', () => ({ nativeBrowserBridge: () => bridge }))
it('keeps one page per workspace tab through session changes and releases it on close', async () => {
  vi.stubGlobal('React', React)
  const store = createSidebarStore({ loadSync: () => null, load: async () => null, save: async () => {} })
  await store.hydrateLayout()
  const service = createBetterSidebarService(store), cleanup: (() => void)[] = []
  const ctx = { betterSidebar: service, effect: (effect: () => () => void) => cleanup.push(effect()), inject() {},
    locale: { bind: () => (key: string) => key, register: () => () => {} } }
  apply(ctx as never)
  store.setSession('mock-A', '/mock-workspace', '/mock-workspace')
  store.reduce(ensureCenter)
  service.openTab({ type: 'browser', url: 'https://mock.example.test/' })
  const descriptor = service.getTab('browser')!
  const tab = allStateLeaves(store.getSnapshot().state!).flatMap(p => p.tabs).find(t => t.type === 'browser')!
  const render = (id: string) => (descriptor.component as (props: TabComponentProps) => { props: { page: BrowserPage } })({ tab, store, scope: { sessionId: id, cwd: '/mock-workspace' }, visible: true } as TabComponentProps)
  const first = render('mock-A').props.page
  first.start()
  store.setSession('mock-B', '/mock-workspace', '/mock-workspace')
  expect(render('mock-B').props.page).toBe(first)
  service.openTab({ type: 'browser' })
  expect(allStateLeaves(store.getSnapshot().state!).flatMap(p => p.tabs).filter(t => t.type === 'browser')).toHaveLength(2)
  service.closeTab(tab.id)
  expect(bridge.send).toHaveBeenCalledWith(expect.objectContaining({ tabId: first.tabId, action: 'dispose' }))
  for (const dispose of cleanup.reverse()) dispose()
  vi.unstubAllGlobals()
})

it.each([false, true])('opens host browser links without changing inspector visibility (%s)', async (inspectorOpen) => {
  vi.stubGlobal('React', React)
  const store = createSidebarStore({ loadSync: () => null, load: async () => null, save: async () => {} })
  await store.hydrateLayout()
  const service = createBetterSidebarService(store), cleanup: (() => void)[] = []
  apply({ betterSidebar: service, effect: (effect: () => () => void) => cleanup.push(effect()), inject() {},
    locale: { bind: () => (key: string) => key, register: () => () => {} } } as never)
  const sessionId = 'mock-link-session' as SessionId
  store.setSession(sessionId, '/mock-project', '/mock-project')
  store.reduce(state => openTabInPanel(ensureCenter(state), 'center', {
    id: sessionId, type: 'workspace-conversation', title: 'Mock conversation',
  }))
  store.reduce(state => updatePanel(state, 'right', { open: inspectorOpen }))
  const tabs = new SidebarRightTabs(kind => kind === 'browser'
    ? { definition: { id: kind, kind, title: () => 'Mock page' }, enabled: true } : undefined)
  const right = new SidebarRight(tabs, service, store)
  try {
    right.openTabIn(sessionId, 'browser', { params: { url: 'https://mock.example.test/first' } })
    const firstState = store.getSnapshot().state!
    const firstPage = allStateLeaves(firstState).flatMap(pane => pane.tabs).find(tab => tab.type === 'browser')!
    const firstLocation = stateLeafWithTab(firstState, firstPage.id)!
    expect(firstLocation.container).toEqual({ kind: 'panel', side: 'center' })
    expect(firstState.panels.right.open).toBe(inspectorOpen)
    expect(firstState.activePane).toBe(firstLocation.leaf.id)
    expect(firstLocation.leaf.id).not.toBe(stateLeafWithTab(firstState, sessionId)!.leaf.id)
    right.openTabIn(sessionId, 'browser', { params: { url: 'https://mock.example.test/second' } })
    const final = store.getSnapshot().state!
    const pages = allStateLeaves(final).flatMap(pane => pane.tabs).filter(tab => tab.type === 'browser')
    expect(final.panels.right.open).toBe(inspectorOpen)
    expect(pages).toHaveLength(2)
    expect(pages.every(page => stateLeafWithTab(final, page.id)!.leaf.id === firstLocation.leaf.id)).toBe(true)
    expect(pages.map(page => page.path)).toEqual(['https://mock.example.test/first', 'https://mock.example.test/second'])
    store.reduce(state => floatTab(state, firstPage.id))
    const floatPane = stateLeafWithTab(store.getSnapshot().state!, firstPage.id)!.leaf.id
    right.openTabIn(sessionId, 'browser', { params: { url: 'https://mock.example.test/float' }, paneId: floatPane as PaneId })
    const floated = store.getSnapshot().state!
    const floatPage = allStateLeaves(floated).flatMap(pane => pane.tabs).find(page => page.path === 'https://mock.example.test/float')!
    expect(stateLeafWithTab(floated, floatPage.id)!.container.kind).toBe('float')
  } finally {
    right.dispose()
    for (const dispose of cleanup.reverse()) dispose()
    vi.unstubAllGlobals()
  }
})
