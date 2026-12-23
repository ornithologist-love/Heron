import { closeTopModal, modalSelector } from '@deepseek-ai/dsh-client-ui-primitives'
import { flushSync } from 'react-dom'
import { collectOpenTabs } from './dock/TabLifecycleHost.tsx'
import { confirmDiscardDraft } from './editor-dirty.ts'
import { isLikelyImeKey } from './ime-guard.ts'
import { t } from './locales.ts'
import type { BetterSidebarService } from './service.ts'
import { allStateLeaves, tabOpenIn } from './state.ts'

type Platform = 'windows' | 'macos' | 'linux'
type Resolution = { status: 'pass' } | { status: 'handled'; run(): void }
type Binding = { code: 'KeyW'; modifiers: readonly ('primary' | 'alt')[] }

/** The optional DSH shortcut service face used by the workbench. */
export interface WorkbenchShortcuts {
  readonly runtime: 'web' | 'desktop'
  readonly platform: Platform
  register(command: {
    id: 'page.close'
    label(): string
    aliases: readonly string[]
    defaults: Partial<Record<`${'web' | 'desktop'}:${Platform}`, Binding>>
    regions: readonly ('page' | 'editable' | 'terminal')[]
    modals: readonly string[]
    resolve(context: { target: Element | null; source?: string; modal: string | null }): Resolution
  }): () => void
  closeWindow(): Promise<void>
}

const PANE = '[data-dsh-pane]'
const SURFACE = '[data-dsh-panel], [data-dsh-float-window], [data-dsh-workbench-center]'
const WORKBENCH_ROOT = '[data-dsh-panel-host], [data-dsh-session-workbench]'
const NATIVE_DIALOG = 'dialog[open]'
const FOREGROUND = `${modalSelector}, ${NATIVE_DIALOG}`
const NATIVE_VIEWPORT = '[data-native-browser-viewport]:not([data-browser-hidden])'
const PASS = { status: 'pass' } as const
const MOD_W: Binding = { code: 'KeyW', modifiers: ['primary'] }
const MOD_ALT_W: Binding = { code: 'KeyW', modifiers: ['primary', 'alt'] }

/** Install the input path for one mounted workbench. Both paths use its close service. */
export function installWorkbenchCloseShortcut(
  host: HTMLElement,
  service: Pick<BetterSidebarService, 'getSnapshot' | 'closeTab'>,
  /** Closes a pane that holds no tabs (the empty-pane start cards). */
  closeEmptyPane?: (paneId: string) => void,
) {
  const doc = host.ownerDocument
  const win = doc.defaultView!
  const native = (win as Window & { dshDesktop?: { nativeBrowser?: {
    subscribeCloseTab?(listener: (guestId: string | null) => void): () => void
  } } }).dshDesktop?.nativeBrowser
  let shortcuts: WorkbenchShortcuts | undefined
  let unregister: (() => void) | undefined
  let recent: { pane: HTMLElement; sessionId: string | undefined } | undefined
  const owns = (element: Element | null): boolean =>
    element !== null
    && (host.contains(element) || element.closest('[data-dsh-session-workbench]') !== null)
    && element.closest(WORKBENCH_ROOT) !== null
  const visible = (pane: HTMLElement): boolean => owns(pane)
    && pane.closest('[hidden], [inert], [aria-hidden="true"]') === null
    && win.getComputedStyle(pane).visibility !== 'hidden'

  const visibleTabs = () => {
    const { state } = service.getSnapshot()
    if (state === undefined) return []
    const extraRoots = [...doc.querySelectorAll<HTMLElement>('[data-dsh-session-workbench]')]
    const paneEls = [
      ...host.querySelectorAll<HTMLElement>(PANE),
      ...extraRoots.flatMap(root => host.contains(root) ? [] : [...root.querySelectorAll<HTMLElement>(PANE)]),
    ]
    const panes = new Map(paneEls.map(pane => [pane.dataset.dshPane, pane]))
    return collectOpenTabs(state).flatMap(({ tab, paneId, visible: tabVisible }) => {
      const pane = panes.get(paneId)
      return tabVisible && pane !== undefined && visible(pane) ? [{ tab, pane }] : []
    })
  }
  const paneOf = (element: Element | null): HTMLElement | undefined => {
    if (element === null || !owns(element)) return undefined
    const pane = element.closest<HTMLElement>(PANE)
    if (pane !== null) return pane
    const surface = element.closest(SURFACE)
    if (surface === null) return undefined
    const tabs = visibleTabs().filter(tab => surface.contains(tab.pane))
    const activePane = service.getSnapshot().state?.activePane
    return (tabs.find(tab => tab.pane.dataset.dshPane === activePane) ?? tabs[0])?.pane
  }
  const isBody = (element: Element | null): boolean =>
    element === null || element === doc.body || element === doc.documentElement
  const remember = (event: Event): void => {
    const pane = paneOf(event.target instanceof Element ? event.target : null)
    recent = pane === undefined ? undefined : { pane, sessionId: service.getSnapshot().sessionId }
  }
  const resolveTab = (target: Element | null) => {
    const { sessionId } = service.getSnapshot()
    if (sessionId === undefined) return undefined
    const element = isBody(target) || target?.getRootNode() !== doc ? doc.activeElement : target
    const pane = isBody(element)
      ? (recent?.sessionId === sessionId ? recent.pane : undefined)
      : paneOf(element)
    const active = pane === undefined ? undefined : visibleTabs().find(tab => tab.pane === pane)
    return active === undefined ? undefined : { ...active, sessionId }
  }
  /** The focused pane when it holds no tabs: Mod+W closes the pane itself. */
  const resolveEmptyPane = (target: Element | null): HTMLElement | undefined => {
    if (closeEmptyPane === undefined) return undefined
    const { sessionId, state } = service.getSnapshot()
    if (sessionId === undefined || state === undefined) return undefined
    const element = isBody(target) || target?.getRootNode() !== doc ? doc.activeElement : target
    const pane = isBody(element)
      ? (recent?.sessionId === sessionId ? recent.pane : undefined)
      : (element === null || !owns(element) ? undefined : element.closest<HTMLElement>(PANE) ?? undefined)
    if (pane === undefined || !visible(pane)) return undefined
    const leaf = allStateLeaves(state).find(candidate => candidate.id === pane.dataset.dshPane)
    return leaf !== undefined && leaf.tabs.length === 0 ? pane : undefined
  }
  const closePane = (pane: HTMLElement): void => {
    const surface = pane.closest(SURFACE)
    const { sessionId } = service.getSnapshot()
    flushSync(() => { closeEmptyPane?.(pane.dataset.dshPane!) })
    recent = undefined
    if (doc.querySelector(FOREGROUND) !== null) return
    const next = service.getSnapshot()
    if (next.sessionId !== sessionId) return
    const tabs = visibleTabs()
    const candidate = tabs.find(target => target.pane.closest(SURFACE) === surface)
      ?? tabs.find(target => target.pane.dataset.dshPane === next.state?.activePane)
      ?? tabs[0]
    if (candidate !== undefined) {
      candidate.pane.focus({ preventScroll: true })
      return
    }
    // Only empty panes remain in this surface: move to one so Mod+W keeps closing.
    const sibling = surface?.isConnected === true
      ? [...surface.querySelectorAll<HTMLElement>(PANE)].find(visible)
      : undefined
    sibling?.focus({ preventScroll: true })
  }

  const close = ({ pane, tab, sessionId }: NonNullable<ReturnType<typeof resolveTab>>): void => {
    if (!confirmDiscardDraft(tab.id, t('closeUnsavedConfirm'), sessionId)) return
    const origin = doc.activeElement
    const surface = pane.closest(SURFACE)
    // Commit the layout before moving focus so even the next keydown sees the surviving pane.
    flushSync(() => { service.closeTab(tab.id, { sessionId }) })
    const next = service.getSnapshot()
    if (next.sessionId !== sessionId || next.state === undefined || tabOpenIn(next.state, tab.id)) return
    recent = undefined
    if (doc.querySelector(FOREGROUND) !== null || (!isBody(doc.activeElement) && doc.activeElement !== origin)) return
    const tabs = visibleTabs()
    const candidate = tabs.find(target => target.pane === pane)
      ?? tabs.find(target => target.pane.closest(SURFACE) === surface)
      ?? tabs.find(target => target.pane.dataset.dshPane === next.state?.activePane)
      ?? tabs[0]
    // The pane just emptied into its start cards: keep focus there so the next Mod+W closes it.
    if (candidate === undefined && pane.isConnected && visible(pane)) pane.focus({ preventScroll: true })
    else candidate?.pane.focus({ preventScroll: true })
  }

  const keydown = (event: KeyboardEvent, target: Element | null, inputDoc: Document): void => {
    // DSH rejects Mod+W in its Web keymap. WebView2 still delivers the DOM key.
    if ((shortcuts?.runtime ?? (doc.documentElement.dataset.platform === undefined ? 'web' : 'desktop')) !== 'web') return
    const mac = shortcuts === undefined ? /mac|iphone|ipad/iu.test(win.navigator.platform) : shortcuts.platform === 'macos'
    if (event.code !== 'KeyW' || event.altKey || event.shiftKey || event.defaultPrevented
      || event.metaKey !== mac || event.ctrlKey === mac || isLikelyImeKey(event)) return
    if (doc.querySelector(FOREGROUND) !== null || (inputDoc !== doc && inputDoc.querySelector(FOREGROUND) !== null)) return
    const active = resolveTab(target)
    const empty = active === undefined ? resolveEmptyPane(target) : undefined
    if (active === undefined && empty === undefined) return
    event.preventDefault()
    event.stopPropagation()
    if (event.repeat) return
    if (active !== undefined) close(active)
    else closePane(empty!)
  }
  const onKey = (event: KeyboardEvent): void => {
    keydown(event, event.target instanceof Element ? event.target : null, doc)
  }
  // WebView2 owns the physical key even inside an opaque iframe or a separate native guest.
  const offNative = native?.subscribeCloseTab?.(guestId => {
    if (doc.querySelector(FOREGROUND) !== null) return
    if (guestId !== null) {
      const viewport = [...doc.querySelectorAll<HTMLElement>(NATIVE_VIEWPORT)]
        .find(element => element.dataset.nativeBrowserViewport === guestId)
      if (viewport === undefined || viewport.closest('[hidden], [inert], [aria-hidden="true"]') !== null) return
      const active = resolveTab(viewport)
      if (active !== undefined && viewport.closest<HTMLElement>('[data-dsh-tab-slot]')?.dataset.dshTabSlot === active.tab.id)
        close(active)
      return
    }
    const active = resolveTab(doc.activeElement)
    if (active !== undefined) close(active)
    else {
      const empty = resolveEmptyPane(doc.activeElement)
      if (empty !== undefined) closePane(empty)
    }
  })
  win.addEventListener('keydown', onKey, true)
  doc.addEventListener('pointerdown', remember, true)
  doc.addEventListener('focusin', remember, true)
  const offFrames = observeFrames(host, (event, frame, inputDoc) => { keydown(event, frame, inputDoc) })

  return {
    register(value: WorkbenchShortcuts): () => void {
      const off = value.register({
        id: 'page.close', label: () => t('close'), aliases: ['close', 'page', 'tab'],
        defaults: {
          'desktop:windows': MOD_W, 'desktop:macos': MOD_W, 'desktop:linux': MOD_W,
          'web:windows': MOD_ALT_W, 'web:macos': MOD_ALT_W,
        },
        regions: ['page', 'editable', 'terminal'], modals: ['settings', 'shortcuts', 'other'],
        resolve: ({ target, source, modal }) => {
          if (doc.querySelector(NATIVE_DIALOG) !== null) return PASS
          if (modal !== null || doc.querySelector(modalSelector) !== null) {
            return { status: 'handled', run: () => { closeTopModal(doc) } }
          }
          const active = resolveTab(target)
          if (active !== undefined) return { status: 'handled', run: () => { close(active) } }
          const empty = resolveEmptyPane(target)
          if (empty !== undefined) return { status: 'handled', run: () => { closePane(empty) } }
          if (value.runtime !== 'desktop' || owns(target) || owns(doc.activeElement)
            || source === 'iframe' || source === 'webview') return PASS
          return { status: 'handled', run: () => {
            void value.closeWindow().catch((error: unknown) => {
              console.error('[dsh-better-sidebar] window close failed:', error)
            })
          } }
        },
      })
      shortcuts = value
      const release = (): void => {
        if (unregister !== release) return
        unregister = undefined
        shortcuts = undefined
        off()
      }
      unregister = release
      return release
    },
    dispose(): void {
      unregister?.()
      offNative?.()
      offFrames()
      win.removeEventListener('keydown', onKey, true)
      doc.removeEventListener('pointerdown', remember, true)
      doc.removeEventListener('focusin', remember, true)
    },
  }
}

/** Keyboard events stay in their own browsing context. Follow accessible frames on mount and navigation. */
function observeFrames(root: HTMLElement | Document, onKey: (event: KeyboardEvent, frame: HTMLIFrameElement, doc: Document) => void): () => void {
  const frames = new Map<HTMLIFrameElement, () => void>()
  const sync = (): void => {
    for (const [frame, off] of frames) {
      if (root.contains(frame)) continue
      off()
      frames.delete(frame)
    }
    for (const frame of root.querySelectorAll('iframe')) {
      if (frames.has(frame)) continue
      let unbind: (() => void) | undefined
      const bind = (): void => {
        unbind?.()
        unbind = undefined
        const doc = frame.contentDocument
        if (doc === null) return
        const keydown = (event: KeyboardEvent): void => { onKey(event, frame, doc) }
        doc.addEventListener('keydown', keydown, true)
        const offNested = observeFrames(doc, (event, _, inputDoc) => {
          if (doc.querySelector(FOREGROUND) === null) onKey(event, frame, inputDoc)
        })
        unbind = () => {
          offNested()
          doc.removeEventListener('keydown', keydown, true)
        }
      }
      frame.addEventListener('load', bind)
      frames.set(frame, () => { frame.removeEventListener('load', bind); unbind?.() })
      bind()
    }
  }
  sync()
  const observer = new MutationObserver(records => {
    if (records.some(({ addedNodes, removedNodes }) => [...addedNodes, ...removedNodes].some(node =>
      node.nodeType === 1 && ((node as Element).matches('iframe') || (node as Element).querySelector('iframe') !== null)))) sync()
  })
  observer.observe(root, { childList: true, subtree: true })
  return () => {
    observer.disconnect()
    for (const off of frames.values()) off()
    frames.clear()
  }
}
