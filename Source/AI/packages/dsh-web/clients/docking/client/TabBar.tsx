/**
 * The tab strip of one pane: tabs share the available width, progressively
 * reduce their chrome, then scroll at their minimum usable width. A four-way split
 * button cluster, and the + menu that opens new tabs (explorer / git). Tabs
 * are draggable; dropping onto another tab inserts before it, dropping on the
 * strip background appends to this pane. Right-clicking a tab opens the tab
 * context menu (close / close others / close to the left / close to the
 * right / close all — every close scoped to this pane — plus reveal the
 * right-clicked tab's file in the OS file manager).
 */
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import clsx from 'clsx'
import {
  IconChevronDownOutlineRegular, IconCloseFillRegular, IconEditOutlineRegular, IconPlusOutlineRegular, Menu, type MenuEntry,
} from '@deepseek-ai/dsh-client-ui-primitives'
import type { DockSide, SidebarTab } from './state.ts'
import { t } from './locales.ts'
import { WorkbenchTabTitle } from './compat/NativeTabSlotHost.tsx'
import css from './sidebar.module.css'
import { tabDensity, tabStripLayout } from './tab-strip-layout.ts'

/** One + menu option. */
export interface NewTabOption {
  id: string
  label: string
  description?: string
  disabled?: boolean
  /** Leading icon (Menu row). */
  icon?: ReactNode
}

/** Drag payload for tab moves (HTML5 DnD dataTransfer). */
export const TAB_DRAG_TYPE = 'application/x-dsh-tab'

export interface TabDragPayload {
  tabId: string
  paneId: string
}

export function serializeDrag(payload: TabDragPayload): string {
  return JSON.stringify(payload)
}

export function parseDrag(raw: string): TabDragPayload | null {
  try {
    const parsed = JSON.parse(raw) as TabDragPayload
    if (typeof parsed.tabId === 'string' && typeof parsed.paneId === 'string') return parsed
    return null
  } catch {
    return null
  }
}

/** Global tab-drag flag: PDF iframes become non-interactive synchronously. */
function setTabDragging(active: boolean): void {
  if (active) document.body.setAttribute('data-dsh-tab-dragging', '')
  else document.body.removeAttribute('data-dsh-tab-dragging')
}

/**
 * In-flight tab drag payload: HTML5 DnD `dragend` does not expose `dataTransfer`
 * payloads in Chromium, so the active drag is tracked here for tear-off-to-float
 * when a drag finishes over empty/non-dock space (`dropEffect === 'none'`).
 */
let activeTabDrag: TabDragPayload | null = null

export function getActiveTabDrag(): TabDragPayload | null {
  return activeTabDrag
}

export function clearActiveTabDrag(): void {
  activeTabDrag = null
}

export function TabBar(props: {
  paneId: string
  side?: DockSide
  activeSessionId?: string
  tabs: SidebarTab[]
  active: string | null
  onActivate: (tabId: string) => void
  onClose: (tabId: string) => void
  /** Only the owning surface decides whether a tab can be renamed. */
  canRenameTab?: (tab: SidebarTab) => boolean
  onRenameTab?: (tab: SidebarTab) => void
  onNewTab: (optionId: string) => void
  /** Primary 1-click `+` action (e.g. New Conversation in Center Canvas), with `newTabOptions` behind the adjacent menu button. */
  primaryNewTab?: NewTabOption
  newTabOptions: NewTabOption[]
  /** Invoke the sole new-tab action directly instead of opening a type menu. */
  directNewTab?: boolean
  /** Drop of a tab from any pane: (payload, insertBeforeTabId | null). */
  onDropTab: (payload: TabDragPayload, before: string | null) => void
  /** Detach a tab into its own floating workbench window (context menu). */
  onFloatTab?: (tabId: string, point?: { x: number; y: number }) => void
  /** Split a tab right or down within its container (context menu). */
  onSplitTab?: (tabId: string, zone: 'right' | 'down') => void
  /** Move a tab directly into another docked container (context menu). */
  onMoveTabToSide?: (tabId: string, targetSide: DockSide) => void
  /** Whether the desktop Center Canvas container exists as a move target. */
  canMoveToCenter?: boolean
  /** Icon resolver for tab labels (reads from the tab descriptor registry). */
  getTabIcon?: (tab: SidebarTab) => ReactNode
  /** Badge resolver for tab labels (reads the descriptor's `badge`; the
   *  resolver returns the rendered pill or null). */
  getTabBadge?: (tab: SidebarTab) => ReactNode
  /**
   * Unread resolver for tab labels: the page has something the reader has not
   * looked at yet (a background activation opened it without taking the column
   * over). Rendered as a small dot beside the label; `false`/undefined draws
   * nothing, so a strip with no marks is byte-identical to one that never had
   * the feature.
   */
  isTabUnread?: (tab: SidebarTab) => boolean
  /**
   * Right-aligned action area resolver for the active tab: returns a
   * ReactNode rendered at the tab strip's right end (between the + button
   * and the panel's close control), or null/undefined for none. Lets a
   * descriptor (e.g. a terminal tab) inject its own toolbar (new / split /
   * restart) directly into the strip instead of a separate header row.
   * Receives the strip's `paneId` alongside the active tab so the resolver
   * can tell WHICH instance's strip it is decorating (split panes each
   * render their own).
   */
  getTabRightActions?: (tab: SidebarTab, paneId: string) => ReactNode
  /** Whether a tab can be closed/detached (false for anchored native tabs like `sidebar-workspaces`). */
  isTabClosable?: (tab: SidebarTab) => boolean
  /** Trailing workbench controls rendered at the far right of the top-right-most Center Canvas strip. */
  topRightControls?: ReactNode
  /**
   * Reveal one tab's associated file in the OS file manager — the tab
   * context menu's reveal row, fed by the shell with the host's open-in-app
   * capability. The row is disabled for a tab with no associated file (no
   * `path`, e.g. the changes / tasks / side-chat / diff pages) and when the
   * shell passes no resolver at all.
   */
  onRevealInFileManager?: (path: string) => void
}) {
  const {
    paneId, side, activeSessionId, tabs, active, onActivate, onClose, onNewTab, canRenameTab, onRenameTab,
    primaryNewTab, newTabOptions, directNewTab, onDropTab, onFloatTab,
    onSplitTab, onMoveTabToSide, canMoveToCenter,
    getTabIcon, getTabBadge, getTabRightActions,
    isTabUnread, isTabClosable, topRightControls,
    onRevealInFileManager,
  } = props
  const canCloseTab = (tab: SidebarTab): boolean => isTabClosable?.(tab) ?? true
  const [menuOpen, setMenuOpen] = useState(false)
  const [paneMenuOpen, setPaneMenuOpen] = useState(false)
  // The tab right-click context menu: the target tab plus the cursor
  // position (the portaled Menu anchors there, following the git lens/FileTree).
  const [tabMenu, setTabMenu] = useState<{ tabId: string; x: number; y: number } | null>(null)
  const [dragOver, setDragOver] = useState(false)
  const listRef = useRef<HTMLDivElement>(null)
  const activeTabRef = useRef<HTMLDivElement>(null)
  const [stripWidth, setStripWidth] = useState<number | null>(null)
  const activeIndex = tabs.findIndex(tab => tab.id === active)
  const layout = tabStripLayout(stripWidth ?? tabs.length * 160, tabs.length, activeIndex >= 0)
  useLayoutEffect(() => {
    const list = listRef.current
    if (list === null) return
    const measure = (): void => {
      if (list.clientWidth > 0) setStripWidth(list.clientWidth)
    }
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(list)
    return () => { observer.disconnect() }
  }, [])
  useLayoutEffect(() => {
    const list = listRef.current, current = activeTabRef.current
    if (list === null || current === null) return
    const viewport = list.getBoundingClientRect(), tab = current.getBoundingClientRect()
    if (tab.left < viewport.left) list.scrollLeft -= viewport.left - tab.left
    else if (tab.right > viewport.right) list.scrollLeft += tab.right - viewport.right
  }, [active, activeIndex, tabs.length, stripWidth, layout.width, layout.activeWidth])
  // The context target's index in the render-time tab snapshot; -1 when the
  // tab disappeared since the menu opened (the menu hides then).
  const tabMenuIndex = tabMenu === null ? -1 : tabs.findIndex(tab => tab.id === tabMenu.tabId)
  // The context target's associated file: `path` carries it for file tabs
  // (editor windows, folder windows included). The changes / tasks /
  // side-chat / diff pages have none — a diff's repo-relative ref is not a
  // path the host could reveal — so the reveal row greys out for them.
  const tabMenuPath = tabs[tabMenuIndex]?.path
  const canReveal = onRevealInFileManager !== undefined && tabMenuPath !== undefined && tabMenuPath !== ''

  // The active tab's right-actions node, resolved up front so the render
  // below can skip the wrapper entirely when there is nothing to show (an
  // empty wrapper is a flex item and would still affect the strip layout).
  // `false` is treated like null: React renders it as nothing anyway.
  const activeRightTab = tabs.find(tab => tab.id === active)
  const rightActions = getTabRightActions !== undefined && activeRightTab !== undefined
    ? getTabRightActions(activeRightTab, paneId)
    : null
  const hasRightActions = rightActions !== null && rightActions !== undefined && rightActions !== false
  const newTab = directNewTab && newTabOptions.length === 1 ? newTabOptions[0] : undefined

  // Middle-click close: the press target is recorded on middle mousedown
  // (preventDefaulted to disarm Chrome's middle-click autoscroll — its
  // indicator is inert here because the strip hides its scrollbar and only
  // the wheel handler scrolls) and the close settles on the first middle
  // mouseup OVER that same tab. Release-position semantics match VS Code
  // (microsoft/vscode#101028) and what users expect from Chrome tabs
  // (crbug/40679924): pressing on a tab and releasing elsewhere cancels the
  // close. The browser dispatches auxclick to the nearest common ancestor of
  // the press/release targets when they differ, so any drift, autoscroll
  // scroll, or tab-list reflow between press and release would otherwise
  // swallow the close; settling on the recorded press target at mouseup
  // keeps release semantics without depending on auxclick delivery.
  const onCloseRef = useRef(onClose)
  const middlePressed = useRef<{ id: string; node: HTMLElement } | null>(null)
  useEffect(() => {
    onCloseRef.current = onClose
  })
  useEffect(() => {
    const onMouseUp = (event: MouseEvent): void => {
      if (event.button !== 1) return
      const pressed = middlePressed.current
      middlePressed.current = null
      // Close only when the release lands on the pressed tab; a drag-away
      // release cancels the press (one-shot per press).
      if (pressed !== null && pressed.node.isConnected && pressed.node.contains(event.target as Node)) {
        onCloseRef.current(pressed.id)
      }
    }
    window.addEventListener('mouseup', onMouseUp)
    return () => { window.removeEventListener('mouseup', onMouseUp) }
  }, [])

  // Wheel over the strip scrolls the tab row horizontally (a plain mouse
  // wheel emits deltaY, which overflow-x alone never consumes). Bound as a
  // native NON-passive listener: React registers onWheel passively at the
  // root, where preventDefault() is a no-op. Modifier keys keep their native
  // meaning (shift = horizontal scroll, ctrl/cmd = zoom), and a strip that
  // does not overflow leaves the event alone so the page scrolls normally.
  useEffect(() => {
    const el = listRef.current
    if (el === null) return
    const onWheel = (event: WheelEvent): void => {
      if (event.shiftKey || event.ctrlKey || event.metaKey || event.altKey) return
      if (el.scrollWidth <= el.clientWidth) return
      event.preventDefault()
      const unit = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? el.clientWidth : 1
      el.scrollLeft += (event.deltaX + event.deltaY) * unit
    }
    el.addEventListener('wheel', onWheel, { passive: false })
    return () => { el.removeEventListener('wheel', onWheel) }
  }, [])

  useEffect(() => {
    const clear = (): void => { setTabDragging(false); setDragOver(false) }
    window.addEventListener('dragend', clear, true)
    window.addEventListener('drop', clear, true)
    window.addEventListener('blur', clear)
    return () => {
      window.removeEventListener('dragend', clear, true)
      window.removeEventListener('drop', clear, true)
      window.removeEventListener('blur', clear)
    }
  }, [])

  return (
    <div
      className={clsx(css.tabBar, dragOver && css.tabBarDrop)}
      data-dsh-tabbar=""
      onDragOver={(event) => {
        // The strip owns drops on itself (merge into this pane); stopping
        // propagation keeps the pane root from also running its edge-zone
        // handler on the same drop.
        event.preventDefault()
        event.stopPropagation()
        setDragOver(true)
      }}
      onDragLeave={() => { setDragOver(false) }}
      onDrop={(event) => {
        event.preventDefault()
        event.stopPropagation()
        setDragOver(false)
        setTabDragging(false)
        const raw = event.dataTransfer.getData(TAB_DRAG_TYPE)
        const payload = parseDrag(raw)
        if (payload !== null) onDropTab(payload, null)
      }}
    >
      <div ref={listRef} className={css.tabList} data-dsh-tab-overflow={layout.overflow || undefined}>
        {tabs.map(tab => {
          const selected = tab.id === active
          const width = selected ? layout.activeWidth : layout.width
          const icon = getTabIcon?.(tab)
          return (
          <div
            key={tab.id}
            ref={selected ? activeTabRef : undefined}
            className={clsx(css.tab, active === tab.id && css.tabActive)}
            style={{ width, flexBasis: width }}
            data-dsh-tab-active={selected || undefined}
            data-dsh-tab-density={tabDensity(width)}
            data-dsh-tab-has-icon={icon !== null && icon !== undefined && icon !== false || undefined}
            data-dsh-tab-closable={canCloseTab(tab) || undefined}
            data-dsh-tab-type={tab.type}
            data-dsh-session-active={tab.type === 'workspace-conversation' && activeSessionId !== undefined && tab.id === activeSessionId ? 'true' : undefined}
            title={tab.title}
            draggable
            onDragStart={(event) => {
              const payload: TabDragPayload = { tabId: tab.id, paneId }
              activeTabDrag = payload
              setTabDragging(true)
              event.dataTransfer.setData(TAB_DRAG_TYPE, serializeDrag(payload))
              event.dataTransfer.effectAllowed = 'move'
            }}
            onDragEnd={() => {
              setTabDragging(false)
              setDragOver(false)
            }}
            onDragOver={(event) => { event.preventDefault(); event.stopPropagation() }}
            onDrop={(event) => {
              event.preventDefault()
              event.stopPropagation()
              setTabDragging(false)
              const raw = event.dataTransfer.getData(TAB_DRAG_TYPE)
              const payload = parseDrag(raw)
              if (payload !== null) onDropTab(payload, tab.id)
            }}
            onClick={() => { onActivate(tab.id) }}
            onMouseDown={(event) => {
              // Middle-click close: record the press target and disarm
              // Chrome's middle-click autoscroll (its indicator is inert
              // here — the strip scrolls via the wheel handler only). The
              // close itself settles on the first middle mouseup over this
              // same tab (window-level), keeping release semantics.
              if (event.button === 1 && canCloseTab(tab)) {
                event.preventDefault()
                middlePressed.current = { id: tab.id, node: event.currentTarget }
              }
            }}
            onContextMenu={(event) => {
              // Take over the browser menu: the tab context menu offers the
              // close operations for this pane. Opening it also dismisses
              // the + menu (only one menu at a time).
              event.preventDefault()
              setMenuOpen(false)
              setTabMenu({ tabId: tab.id, x: event.clientX, y: event.clientY })
            }}
          >
            {icon !== null && icon !== undefined && icon !== false && <span className={css.tabIdentity}>{icon}</span>}
            <span className={css.tabStatus}>{getTabBadge?.(tab) ?? null}</span>
            <span className={css.tabTitle} onDoubleClick={onRenameTab === undefined ? undefined : () => {
              if (canRenameTab?.(tab)) onRenameTab(tab)
            }}><WorkbenchTabTitle tab={tab} /></span>
            {isTabUnread?.(tab) === true
              ? (
                <span
                  className={css.tabUnreadDot}
                  role="img"
                  aria-label={t('tabUnread')}
                  title={t('tabUnread')}
                />
              )
              : null}
            {canCloseTab(tab) && (
              <button
                type="button"
                className={css.tabClose}
                aria-label={t('close')}
                onClick={(event) => {
                  event.stopPropagation()
                  onClose(tab.id)
                }}
              >
                <IconCloseFillRegular size={14} />
              </button>
            )}
          </div>
          )
        })}
      </div>
      <div className={css.tabNewActions}>
        {/*
          New-tab actions sit outside the scroll budget and remain reachable
          even when the tab strip reaches its minimum widths. When `primaryNewTab`
          is supplied (Center Canvas), `+` executes it in 1 click and the
          adjacent chevron opens the full tool menu.
        */}
        {primaryNewTab !== undefined ? (
          <div className={css.tabBarSplitNew}>
            <button
              type="button"
              className={css.tabBarPlus}
              aria-label={primaryNewTab.label}
              title={primaryNewTab.label}
              disabled={primaryNewTab.disabled}
              onClick={() => {
                onNewTab(primaryNewTab.id)
                setMenuOpen(false)
                setTabMenu(null)
              }}
            >
              <IconPlusOutlineRegular size={14} />
            </button>
            {newTabOptions.length > 0 && (
              <Menu
                open={menuOpen}
                onClose={() => { setMenuOpen(false) }}
                items={newTabOptions.map(option => ({
                  id: option.id,
                  label: option.label,
                  ...(option.disabled === true ? { disabled: true } : {}),
                  ...(option.icon !== undefined ? { icon: option.icon } : {}),
                }))}
                onSelect={(id) => {
                  onNewTab(id)
                  setMenuOpen(false)
                }}
                portal
                compact
                align="end"
                anchor={(
                  <button
                    type="button"
                    className={css.tabBarPlusMore}
                    data-dsh-tabbar-tools-trigger=""
                    aria-label={t('openToolsMenu')}
                    title={t('openToolsMenu')}
                    aria-expanded={menuOpen}
                    onClick={() => {
                      setMenuOpen(v => !v)
                      setTabMenu(null)
                    }}
                  >
                    <IconChevronDownOutlineRegular size={12} />
                  </button>
                )}
              />
            )}
          </div>
        ) : (
          <Menu
            open={menuOpen}
            onClose={() => { setMenuOpen(false) }}
            items={newTabOptions.map(option => ({
              id: option.id,
              label: option.label,
              ...(option.disabled === true ? { disabled: true } : {}),
              ...(option.icon !== undefined ? { icon: option.icon } : {}),
            }))}
            onSelect={(id) => {
              onNewTab(id)
              setMenuOpen(false)
            }}
            portal
            compact
            align="end"
            anchor={(
              <button
                type="button"
                className={css.tabBarPlus}
                aria-label={newTab?.label ?? t('newTab')}
                title={newTab?.label ?? t('newTab')}
                disabled={newTab?.disabled}
                onClick={() => {
                  if (newTab === undefined) setMenuOpen(v => !v)
                  else onNewTab(newTab.id)
                  setTabMenu(null)
                }}
              >
                <IconPlusOutlineRegular size={14} />
              </button>
            )}
          />
        )}
        {/*
          The tab context menu, positioned at the right-click cursor (portal
          so the panel's overflow clip cannot crop it). Close operations are
          scoped to THIS pane: "close others/left/right/all" walk the
          render-time tab snapshot and reuse the per-tab onClose path (which
          routes through the service), so every closed tab runs its own
          lifecycle and the target tab is only closed by the operations that
          mean it (close / close all). "Close all" is always available: the
          menu only opens from a tab, so the pane always holds at least one.
        */}
        <Menu
          open={tabMenu !== null && tabMenuIndex >= 0}
          onClose={() => { setTabMenu(null) }}
          items={(() => {
            const targetTab = tabMenuIndex >= 0 ? tabs[tabMenuIndex] : undefined
            const targetClosable = targetTab === undefined ? true : canCloseTab(targetTab)
            const hasClosableOthers = tabs.some((tab, i) => i !== tabMenuIndex && canCloseTab(tab))
            const hasClosableLeft = tabs.slice(0, Math.max(0, tabMenuIndex)).some(canCloseTab)
            const hasClosableRight = tabs.slice(tabMenuIndex + 1).some(canCloseTab)
            const hasAnyClosable = tabs.some(canCloseTab)
            return [
              ...(targetTab !== undefined && onRenameTab !== undefined && canRenameTab?.(targetTab)
                ? [{ id: 'rename', label: t('rename'), icon: <IconEditOutlineRegular size={16} /> }] : []),
              { id: 'close', label: t('close'), ...(targetClosable ? {} : { disabled: true }) },
              { id: 'closeOthers', label: t('closeOtherTabs'), ...(hasClosableOthers ? {} : { disabled: true }) },
              { id: 'closeLeft', label: t('closeLeftTabs'), ...(hasClosableLeft ? {} : { disabled: true }) },
              { id: 'closeRight', label: t('closeRightTabs'), ...(hasClosableRight ? {} : { disabled: true }) },
              { id: 'closeAll', label: t('closeAllTabs'), ...(hasAnyClosable ? {} : { disabled: true }) },
              { id: 'revealInFileManager', label: t('revealTabInFileManager'), ...(canReveal ? {} : { disabled: true }) },
              ...((onSplitTab !== undefined || onMoveTabToSide !== undefined || onFloatTab !== undefined)
                ? [{ type: 'separator' as const, id: 'sep-dock' }]
                : []),
              ...(onSplitTab === undefined ? [] : [
                { id: 'splitRight', label: t('splitTabRight'), ...(tabs.length <= 1 ? { disabled: true } : {}) },
                { id: 'splitDown', label: t('splitTabDown'), ...(tabs.length <= 1 ? { disabled: true } : {}) },
              ]),
              ...(onMoveTabToSide === undefined || !targetClosable ? [] : [
                ...(canMoveToCenter !== true && side !== 'left' ? [{ id: 'moveLeft', label: t('moveTabToLeftDrawer') }] : []),
                ...(canMoveToCenter === true && side !== 'center' ? [{ id: 'moveCenter', label: t('moveTabToCenter') }] : []),
                ...(canMoveToCenter !== true && side !== 'right' ? [{ id: 'moveRight', label: t('moveTabToRightDrawer') }] : []),
              ]),
              ...(onFloatTab === undefined || !targetClosable ? [] : [{ id: 'floatTab', label: t('moveToFloatingWindow') }]),
            ] satisfies MenuEntry[]
          })()}
          onSelect={(id) => {
            const target = tabMenu
            if (target === null) return
            setTabMenu(null)
            const index = tabs.findIndex(tab => tab.id === target.tabId)
            if (index < 0) return
            if (id === 'rename') {
              const tab = tabs[index]!
              if (canRenameTab?.(tab)) onRenameTab?.(tab)
            } else if (id === 'floatTab') {
              onFloatTab?.(target.tabId, { x: target.x, y: target.y })
            } else if (id === 'splitRight') {
              onSplitTab?.(target.tabId, 'right')
            } else if (id === 'splitDown') {
              onSplitTab?.(target.tabId, 'down')
            } else if (id === 'moveLeft') {
              onMoveTabToSide?.(target.tabId, 'left')
            } else if (id === 'moveCenter') {
              onMoveTabToSide?.(target.tabId, 'center')
            } else if (id === 'moveRight') {
              onMoveTabToSide?.(target.tabId, 'right')
            } else if (id === 'close') {
              if (canCloseTab(tabs[index]!)) onClose(target.tabId)
            } else if (id === 'closeOthers') {
              for (const tab of tabs) {
                if (tab.id !== target.tabId && canCloseTab(tab)) onClose(tab.id)
              }
            } else if (id === 'closeLeft') {
              for (const tab of tabs.slice(0, index)) {
                if (canCloseTab(tab)) onClose(tab.id)
              }
            } else if (id === 'closeRight') {
              for (const tab of tabs.slice(index + 1)) {
                if (canCloseTab(tab)) onClose(tab.id)
              }
            } else if (id === 'closeAll') {
              for (const tab of tabs) {
                if (canCloseTab(tab)) onClose(tab.id)
              }
            } else if (id === 'revealInFileManager') {
              const path = tabs[index]?.path
              if (path !== undefined && path !== '') onRevealInFileManager?.(path)
            }
          }}
          portal
          compact
          contextual
          align="start"
          anchorPoint={tabMenu === null ? undefined : { x: tabMenu.x, y: tabMenu.y }}
          anchor={<span />}
        />
      </div>
      {hasRightActions ? <div className={css.tabBarRightActions}>{rightActions}</div> : null}
      {side === 'center' && activeRightTab !== undefined && (onSplitTab !== undefined || onFloatTab !== undefined) ? (
        <Menu
          open={paneMenuOpen}
          onClose={() => { setPaneMenuOpen(false) }}
          items={[
            ...(onSplitTab === undefined ? [] : [
              { id: 'splitRight', label: t('splitTabRight'), ...(tabs.length <= 1 ? { disabled: true } : {}) },
              { id: 'splitDown', label: t('splitTabDown'), ...(tabs.length <= 1 ? { disabled: true } : {}) },
            ]),
            ...(onFloatTab === undefined ? [] : [
              { id: 'floatTab', label: t('moveToFloatingWindow') },
            ]),
            { type: 'separator' as const, id: 'sep-pane-close' },
            { id: 'closeAll', label: t('closeAllTabs') },
          ]}
          onSelect={(id) => {
            setPaneMenuOpen(false)
            if (id === 'splitRight') onSplitTab?.(activeRightTab.id, 'right')
            else if (id === 'splitDown') onSplitTab?.(activeRightTab.id, 'down')
            else if (id === 'floatTab') onFloatTab?.(activeRightTab.id)
            else if (id === 'closeAll') {
              for (const tab of tabs) {
                if (canCloseTab(tab)) onClose(tab.id)
              }
            }
          }}
          portal
          compact
          align="end"
          anchor={(
            <button
              type="button"
              className={css.tabBarPaneMore}
              data-dsh-pane-more=""
              aria-label={t('layoutPresets')}
              aria-expanded={paneMenuOpen}
              onClick={() => {
                setPaneMenuOpen(v => !v)
                setMenuOpen(false)
                setTabMenu(null)
              }}
            >
              <svg width="14" height="14" viewBox="0 0 16 16" fill="currentColor" aria-hidden="true">
                <circle cx="3.5" cy="8" r="1.2" />
                <circle cx="8" cy="8" r="1.2" />
                <circle cx="12.5" cy="8" r="1.2" />
              </svg>
            </button>
          )}
        />
      ) : null}
      {topRightControls !== undefined && topRightControls !== null && topRightControls !== false
        ? <div className={css.tabBarTopRight}>{topRightControls}</div>
        : null}
    </div>
  )
}
