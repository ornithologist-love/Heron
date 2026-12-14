// @vitest-environment jsdom
// Anchor: docs/host-contracts.md
import { act, useSyncExternalStore } from 'react'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import { afterEach, expect, it, vi } from 'vitest'
import { SidebarRight } from '../src/client/compat/sidebar-right.ts'
import { SidebarRightTabs } from '../src/client/compat/sidebar-right-tabs.ts'
import { DockTree } from '../src/client/dock/DockTree.tsx'
import type { WorkbenchActions } from '../src/client/dock/Pane.tsx'
import { createBetterSidebarService } from '../src/client/service.ts'
import { closeEmptyPane, createSidebarStore, floatTab, splitPane, tabOpenIn, type SidebarTab } from '../src/client/state.ts'
import { installWorkbenchCloseShortcut, type WorkbenchShortcuts } from '../src/client/workbench-close-shortcut.ts'
import { renderRoot, setupReactAct } from './test-utils.ts'

setupReactAct()

const sessionId = 'mock-shortcut-session' as SessionId
const noop = (): void => {}
const cleanups: (() => void)[] = []
afterEach(() => {
  for (const clean of cleanups.splice(0).reverse()) clean()
})

function setup() {
  const store = createSidebarStore()
  store.setSession(sessionId)
  const service = createBetterSidebarService(store, (id, tabId) => right.closeDockTab(id, tabId))
  const nativeTabs = new SidebarRightTabs()
  const right = new SidebarRight(nativeTabs, service, store)
  const offMounted = right.observeMounted({ getSnapshot: () => ({ key: sessionId }), subscribe: () => noop })
  const offLayout = right.observeLayout()
  cleanups.push(() => { offMounted(); offLayout(); right.dispose(); localStorage.clear() })
  for (const id of ['editor', 'mock-custom']) service.registerTab({ id, title: id, multiple: true, component: () => null })
  const actions: WorkbenchActions = {
    closeTab: (_pane, id) => { service.closeTab(id, { sessionId }) },
    activateTab: (_pane, id) => { service.activateTab(id, { sessionId }) },
    focusPane: noop, moveTabToEdge: noop, moveTabBefore: noop, resizeSplit: noop,
  }
  const subscribe = store.subscribe.bind(store)
  const getSnapshot = store.getSnapshot.bind(store)
  function Fixture() {
    const { state } = useSyncExternalStore(subscribe, getSnapshot)
    if (state === undefined) return null
    const renderTab = (tab: SidebarTab, active: boolean) => !active ? null : tab.type === 'editor'
      ? <textarea data-mock-tab={tab.id} />
      : <button data-mock-tab={tab.id} />
    const dock = { state, actions, newTabOptions: [], renderTab, onNewTab: noop }
    return <>
      <textarea aria-label="Mock chat input" />
      <div data-dsh-panel-host>
        {Object.entries(state.panels).map(([side, panel]) => panel.open && (
          <div key={side} data-dsh-panel={side}><DockTree {...dock} tree={panel.tree} /></div>
        ))}
        {state.floats.map(win => (
          <div key={win.id} data-dsh-float-window={win.id}><DockTree {...dock} tree={win.tree} /></div>
        ))}
      </div>
    </>
  }
  const { container, unmount } = renderRoot(<Fixture />)
  cleanups.push(unmount)
  const input = installWorkbenchCloseShortcut(container, service,
    paneId => { store.reduce(state => closeEmptyPane(state, paneId)) })
  cleanups.push(input.dispose)

  const open = (id: string, type = 'mock-custom', target: 'bottom' | 'right' = 'right'): void => {
    act(() => { service.openTab({ id, type, target }, { sessionId }) })
  }
  const isOpen = (id: string): boolean => tabOpenIn(store.getSnapshot().state!, id)
  const tabBody = (id: string): HTMLElement => container.querySelector<HTMLElement>(`[data-mock-tab="${id}"]`)!
  const chat = container.querySelector<HTMLTextAreaElement>('[aria-label="Mock chat input"]')!
  return { open, isOpen, tabBody, chat, store, right, input }
}

function press(target = document.activeElement!, modifiers: KeyboardEventInit = { ctrlKey: true }): KeyboardEvent {
  const event = new KeyboardEvent('keydown', { code: 'KeyW', key: 'w', bubbles: true, cancelable: true, ...modifiers })
  act(() => { target.dispatchEvent(event) })
  return event
}

function register(input: ReturnType<typeof installWorkbenchCloseShortcut>, runtime: 'web' | 'desktop', platform: 'windows' | 'macos' = 'windows') {
  const off = vi.fn()
  const service = { runtime, platform, register: vi.fn<WorkbenchShortcuts['register']>(() => off), closeWindow: vi.fn(async () => {}) }
  cleanups.push(input.register(service))
  return { command: service.register.mock.calls[0]![0], closeWindow: service.closeWindow, off }
}

it.each(['editor', 'mock-custom'])('closes the active %s tab in the focused dock pane', (type) => {
  const f = setup()
  f.open('keep', 'mock-custom', 'bottom')
  f.open('close', type)
  f.tabBody('close').focus()
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('close')).toBe(false)
  expect(f.isOpen('keep')).toBe(true)
})

it('closes a focused empty split pane (start cards) and keeps its sibling', () => {
  const f = setup()
  f.open('keep')
  act(() => { f.store.reduce(state => splitPane(state, 'row')) })
  const panes = () => [...document.querySelectorAll<HTMLElement>('[data-dsh-panel="right"] [data-dsh-pane]')]
  expect(panes()).toHaveLength(2)
  const empty = panes().find(pane => pane.querySelector('[data-mock-tab]') === null)!
  empty.focus()
  expect(press().defaultPrevented).toBe(true)
  expect(panes()).toHaveLength(1)
  expect(f.isOpen('keep')).toBe(true)
})

it('collapses the panel when its only pane is empty', () => {
  const f = setup()
  f.open('only')
  f.tabBody('only').focus()
  press()
  const state = () => f.store.getSnapshot().state!
  expect(state().panels.right.open).toBe(true)
  // Focus stays on the emptied pane, so a second Mod+W closes it without clicking.
  expect(document.activeElement?.matches('[data-dsh-pane]')).toBe(true)
  expect(press().defaultPrevented).toBe(true)
  expect(state().panels.right.open).toBe(false)
})

it('uses native close cleanup and aborts the slot occurrence', () => {
  const f = setup()
  const handler = vi.fn()
  f.right.registerCloseHandler('mock-native', handler)
  act(() => { f.right.openTab('mock-native') })
  const tab = f.right.active()!
  const { signal } = f.right.tabDomain.occurrence(sessionId, tab)
  f.tabBody(tab.id).focus()
  expect(press().defaultPrevented).toBe(true)
  expect(handler).toHaveBeenCalledExactlyOnceWith(sessionId, tab)
  expect(signal.aborted).toBe(true)
  expect(f.isOpen(tab.id)).toBe(false)
})

it('closes the focused floating tab and hands focus back to a surviving dock pane', () => {
  const f = setup()
  f.open('dock')
  f.open('float')
  act(() => { f.store.reduce(state => floatTab(state, 'float')) })
  const content = f.tabBody('float')
  expect(content.closest('[data-dsh-float-window]')).not.toBeNull()
  content.focus()
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('float')).toBe(false)
  expect(f.store.getSnapshot().state?.floats).toHaveLength(0)
  expect(document.activeElement).toBe(f.tabBody('dock').closest('[data-dsh-pane]'))
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('dock')).toBe(false)
})

it('supports successive presses in the same pane and ignores key auto-repeat', () => {
  const f = setup()
  f.open('next')
  f.open('current')
  f.tabBody('current').focus()
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('current')).toBe(false)
  expect(document.activeElement).toBe(f.tabBody('next').closest('[data-dsh-pane]'))
  expect(press(document.activeElement!, { ctrlKey: true, repeat: true }).defaultPrevented).toBe(true)
  expect(f.isOpen('next')).toBe(true)
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('next')).toBe(false)
})

it('uses the last interacted pane when focus is on body and clears it after chat focus', () => {
  const f = setup()
  f.open('next')
  f.open('current')
  const body = f.tabBody('current')
  body.dispatchEvent(new MouseEvent('pointerdown', { bubbles: true }))
  expect(document.activeElement).toBe(document.body)
  expect(press().defaultPrevented).toBe(true)
  expect(f.isOpen('current')).toBe(false)
  f.chat.focus()
  expect(press().defaultPrevented).toBe(false)
  f.chat.blur()
  expect(press().defaultPrevented).toBe(false)
  expect(f.isOpen('next')).toBe(true)
})

it.each(['DSH', 'HTML'])('leaves the key with a foreground %s dialog even if focus is still in a pane', (kind) => {
  const f = setup()
  f.open('behind-dialog')
  f.tabBody('behind-dialog').focus()
  const dialog = document.createElement(kind === 'HTML' ? 'dialog' : 'div')
  if (kind === 'HTML') dialog.setAttribute('open', '')
  else {
    dialog.setAttribute('role', 'dialog')
    dialog.setAttribute('aria-modal', 'true')
  }
  document.body.append(dialog)
  cleanups.push(() => { dialog.remove() })
  expect(press().defaultPrevented).toBe(false)
  expect(f.isOpen('behind-dialog')).toBe(true)
})

it('handles Cmd+W in a nested same-origin frame on macOS Web', async () => {
  const f = setup()
  const { command } = register(f.input, 'web', 'macos')
  expect(command.id).toBe('page.close')
  expect(command.defaults['web:macos']?.modifiers).toEqual(['primary', 'alt'])
  f.open('preview')
  const pane = f.tabBody('preview').closest('[data-dsh-pane]')!
  const outer = document.createElement('iframe')
  pane.appendChild(outer)
  const inner = outer.contentDocument!.createElement('iframe')
  outer.contentDocument!.body.appendChild(inner)
  const content = inner.contentDocument!.createElement('button')
  inner.contentDocument!.body.appendChild(content)
  await Promise.resolve()
  content.focus()
  expect(press(content).defaultPrevented).toBe(false)
  expect(press(content, { metaKey: true }).defaultPrevented).toBe(true)
  expect(f.isOpen('preview')).toBe(false)
})

it('leaves Desktop DOM delivery to DSH and preserves its native close-window action outside the workbench', () => {
  const f = setup()
  const { command, closeWindow, off } = register(f.input, 'desktop')
  expect(command.defaults['desktop:windows']?.modifiers).toEqual(['primary'])
  f.open('desktop')
  f.tabBody('desktop').focus()
  expect(press().defaultPrevented).toBe(false)
  expect(f.isOpen('desktop')).toBe(true)
  const closeTab = command.resolve({ target: f.tabBody('desktop'), modal: null })
  expect(closeTab.status).toBe('handled')
  if (closeTab.status === 'handled') act(() => { closeTab.run() })
  expect(f.isOpen('desktop')).toBe(false)
  expect(closeWindow).not.toHaveBeenCalled()
  f.chat.focus()
  const closeApp = command.resolve({ target: f.chat, modal: null })
  expect(closeApp.status).toBe('handled')
  if (closeApp.status === 'handled') closeApp.run()
  expect(closeWindow).toHaveBeenCalledOnce()
  f.input.dispose()
  expect(off).toHaveBeenCalledOnce()
})
