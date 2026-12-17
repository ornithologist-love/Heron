/**
 * Leaf Pane component (`PaneView`): renders the TabBar, 5-zone VSCode-style
 * drag-and-drop overlay (`left` / `right` / `up` / `down` / `center`),
 * empty-pane welcome cards, and the tab content slots (backed by
 * `TabPortalSlot` for zero-unmount cross-pane / cross-panel persistence).
 */
import { useEffect, useRef, useState, type ReactNode } from 'react'
import { Tooltip } from '@deepseek-ai/dsh-client-ui-primitives'
import clsx from 'clsx'
import type { DockPaneNode, DockSide, DropZone, SidebarTab } from '../state.ts'
import { TAB_DRAG_TYPE, TabBar, type NewTabOption, parseDrag, type TabDragPayload } from '../TabBar.tsx'
import { DockCompass, compassZoneAtPoint } from './DockCompass.tsx'
import { TabPortalSlot } from './TabLifecycleHost.tsx'
import css from '../sidebar.module.css'

/** Actions a pane or split tree needs (bound to the store by the sidebar shell). */
export interface WorkbenchActions {
  /** Native conversation controls finish their click before changing the main Session. */
  deferPointerFocus?: boolean
  canRenameTab?: (tab: SidebarTab) => boolean
  renameTab?: (tab: SidebarTab) => void
  closeTab: (paneId: string, tabId: string) => void
  activateTab: (paneId: string, tabId: string) => void
  /** Make a pane the target of newly opened tabs (click focus). */
  focusPane: (paneId: string) => void
  /** AvalonDock / VSCode drag gesture: edge → split the target pane, center → merge. */
  moveTabToEdge: (payload: TabDragPayload, toPane: string, zone: DropZone) => void
  /** Reorder within a pane (drop onto another tab inserts before it). */
  moveTabBefore: (payload: TabDragPayload, toPane: string, beforeTabId: string) => void
  /** Detach a tab into its own floating workbench window. */
  floatTab?: (tabId: string, point?: { x: number; y: number }) => void
  /** Split a tab right or down within its container (context menu). */
  splitTab?: (paneId: string, tabId: string, zone: 'right' | 'down') => void
  /** Move a tab directly into another docked container (context menu). */
  moveTabToSide?: (paneId: string, tabId: string, targetSide: DockSide) => void
  resizeSplit: (splitId: string, index: number, deltaFrac: number) => void
}

/** Map a pointer position inside a pane to the VSCode drop zone (25% edges). */
export function zoneAt(event: Pick<DragEvent, 'clientX' | 'clientY'>, pane: HTMLElement): DropZone {
  const rect = pane.getBoundingClientRect()
  if (rect.width === 0 || rect.height === 0) return 'center'
  const x = (event.clientX - rect.left) / rect.width
  const y = (event.clientY - rect.top) / rect.height
  if (x < 0.25) return 'left'
  if (x > 0.75) return 'right'
  if (y < 0.25) return 'up'
  if (y > 0.75) return 'down'
  return 'center'
}

/** An empty pane's welcome cards: the openable types as cards, clicked to open. */
export function PaneEmptyCards(props: {
  newTabOptions: NewTabOption[]
  onNewTab: (optionId: string) => void
}) {
  const { newTabOptions, onNewTab } = props
  return (
    <div className={css.paneEmptyCards}>
      {newTabOptions.map(option => {
        const card = (
          <button
            type="button"
            className={css.paneCard}
            disabled={option.disabled === true}
            onClick={() => { onNewTab(option.id) }}
          >
            {option.icon ?? null}
            <span>{option.label}</span>
          </button>
        )
        return (
          <Tooltip key={option.id} label={option.description ?? option.label} side="bottom" delayMs={350}>
            {card}
          </Tooltip>
        )
      })}
    </div>
  )
}

export interface PaneViewProps {
  leaf: DockPaneNode
  side?: DockSide
  canMoveToCenter?: boolean
  activeSessionId?: string
  primaryNewTab?: NewTabOption
  newTabOptions: NewTabOption[]
  actions: WorkbenchActions
  directNewTab?: boolean
  focused?: boolean
  /** Hide the pane's tab strip (e.g. solo native `ui-workspace` in the left sidebar at rest). */
  hideTabBar?: boolean
  /** Trailing controls rendered at the far right of this pane's TabBar. */
  topRightControls?: ReactNode
  /** Whether a tab can be closed/detached. */
  isTabClosable?: (tab: SidebarTab) => boolean
  onNewTab: (optionId: string, paneId: string) => void
  renderTab: (tab: SidebarTab, active: boolean, paneId: string) => ReactNode
  getTabIcon?: (tab: SidebarTab) => ReactNode
  getTabBadge?: (tab: SidebarTab) => ReactNode
  isTabUnread?: (tab: SidebarTab) => boolean
  getTabRightActions?: (tab: SidebarTab, paneId: string) => ReactNode
  onRevealInFileManager?: (path: string) => void
}

/** A leaf pane: tab strip + active content slot + 5-zone drop target for tabs. */
export function PaneView(props: PaneViewProps) {
  const {
    leaf, side, canMoveToCenter, activeSessionId, primaryNewTab, newTabOptions, actions, directNewTab, focused,
    hideTabBar = false, topRightControls, isTabClosable, onNewTab, renderTab,
    getTabIcon, getTabBadge, getTabRightActions, onRevealInFileManager, isTabUnread,
  } = props
  const [dropZone, setDropZone] = useState<DropZone | null>(null)
  const activeTab = leaf.tabs.find(tab => tab.id === leaf.active) ?? leaf.tabs[leaf.tabs.length - 1]
  const paneRef = useRef<HTMLDivElement | null>(null)
  const actionsRef = useRef(actions)
  actionsRef.current = actions
  const dropZoneRef = useRef(dropZone)
  dropZoneRef.current = dropZone
  const tracksFocus = actions.deferPointerFocus === true

  useEffect(() => {
    const clear = (): void => { setDropZone(null) }
    window.addEventListener('dragend', clear, true)
    window.addEventListener('drop', clear, true)
    window.addEventListener('blur', clear)
    return () => {
      window.removeEventListener('dragend', clear, true)
      window.removeEventListener('drop', clear, true)
      window.removeEventListener('blur', clear)
    }
  }, [])

  // Native DOM listeners on the pane root: tab contents are rendered via
  // out-of-band React portals (TabLifecycleHost), so React synthetic events
  // inside TabContent bubble to TabLifecycleHost and SKIP PaneView's React
  // handlers. Native DOM events follow the actual DOM tree (hostEl -> slot ->
  // paneEl), keeping click-to-focus and 5-zone tab drag-drop working over live
  // editors, file trees, and terminals.
  useEffect(() => {
    const paneEl = paneRef.current
    if (paneEl === null) return
    const isTabBarTarget = (target: EventTarget | null): boolean =>
      target instanceof Element && target.closest('[data-dsh-tabbar]') !== null
    const isTabDrag = (event: DragEvent): boolean =>
      event.dataTransfer?.types.includes(TAB_DRAG_TYPE) === true

    const resolveZone = (event: DragEvent): DropZone =>
      compassZoneAtPoint(event.clientX, event.clientY, paneEl) ?? zoneAt(event, paneEl)

    const focus = (event: Event): void => {
      if (tracksFocus && isTabBarTarget(event.target)) return
      actionsRef.current.focusPane(leaf.id)
    }
    let pointerActive = false
    const beginPointer = (): void => { pointerActive = true }
    const endPointer = (): void => { pointerActive = false }
    const focusEditor = (event: FocusEvent): void => {
      if (!pointerActive && event.target instanceof Element
        && event.target.closest('[contenteditable], textarea, input') !== null) {
        focus(event)
      }
    }
    const onDragOver = (event: DragEvent): void => {
      if (isTabBarTarget(event.target)) {
        if (dropZoneRef.current !== null) setDropZone(null)
        return
      }
      if (!isTabDrag(event)) return
      event.preventDefault()
      if (event.dataTransfer !== null) event.dataTransfer.dropEffect = 'move'
      const zone = resolveZone(event)
      if (dropZoneRef.current !== zone) setDropZone(zone)
    }
    const onDragLeave = (event: DragEvent): void => {
      if (!paneEl.contains(event.relatedTarget as Node | null)) {
        setDropZone(null)
      }
    }
    const onDrop = (event: DragEvent): void => {
      if (isTabBarTarget(event.target)) {
        setDropZone(null)
        return
      }
      const raw = event.dataTransfer?.getData(TAB_DRAG_TYPE) ?? ''
      const payload = parseDrag(raw)
      if (payload === null) return
      event.preventDefault()
      event.stopPropagation()
      const zone = compassZoneAtPoint(event.clientX, event.clientY, paneEl) ?? dropZoneRef.current ?? zoneAt(event, paneEl)
      setDropZone(null)
      actionsRef.current.moveTabToEdge(payload, leaf.id, zone)
    }

    // A Session pane can change the composer's occurrence when it becomes
    // primary. Let a pointer click reach the native control before that update.
    const focusEvent = tracksFocus ? 'click' : 'pointerdown'
    paneEl.addEventListener(focusEvent, focus, !tracksFocus)
    if (tracksFocus) {
      // The native Send button focuses its editor in mousedown, before click.
      paneEl.addEventListener('pointerdown', beginPointer, true)
      paneEl.addEventListener('focusin', focusEditor)
      window.addEventListener('pointerup', endPointer, true)
      window.addEventListener('pointercancel', endPointer, true)
      window.addEventListener('blur', endPointer)
    }
    paneEl.addEventListener('dragover', onDragOver)
    paneEl.addEventListener('dragleave', onDragLeave)
    paneEl.addEventListener('drop', onDrop)
    return () => {
      paneEl.removeEventListener(focusEvent, focus, !tracksFocus)
      if (tracksFocus) {
        paneEl.removeEventListener('pointerdown', beginPointer, true)
        paneEl.removeEventListener('focusin', focusEditor)
        window.removeEventListener('pointerup', endPointer, true)
        window.removeEventListener('pointercancel', endPointer, true)
        window.removeEventListener('blur', endPointer)
      }
      paneEl.removeEventListener('dragover', onDragOver)
      paneEl.removeEventListener('dragleave', onDragLeave)
      paneEl.removeEventListener('drop', onDrop)
    }
  }, [leaf.id, tracksFocus])

  return (
    <div
      ref={paneRef}
      className={clsx(css.pane, dropZone !== null && css.paneDrop)}
      data-dsh-pane={leaf.id}
      data-dsh-pane-focused={focused}
      tabIndex={-1}
    >
      {dropZone !== null && (
        <>
          <div className={clsx(css.dropOverlay, css[`drop${dropZone[0]!.toUpperCase()}${dropZone.slice(1)}`])} data-dsh-drop-preview={dropZone} />
          <DockCompass activeZone={dropZone} />
        </>
      )}
      {!hideTabBar && (
        <TabBar
          paneId={leaf.id}
          side={side}
          canMoveToCenter={canMoveToCenter}
          activeSessionId={activeSessionId}
          tabs={leaf.tabs}
          active={leaf.active}
          canRenameTab={actions.canRenameTab}
          onRenameTab={actions.renameTab}
          onActivate={(tabId) => { actions.activateTab(leaf.id, tabId) }}
          onClose={(tabId) => { actions.closeTab(leaf.id, tabId) }}
          onFloatTab={actions.floatTab === undefined ? undefined : (tabId, point) => { actions.floatTab?.(tabId, point) }}
          onSplitTab={actions.splitTab === undefined ? undefined : (tabId, zone) => { actions.splitTab?.(leaf.id, tabId, zone) }}
          onMoveTabToSide={actions.moveTabToSide === undefined ? undefined : (tabId, targetSide) => { actions.moveTabToSide?.(leaf.id, tabId, targetSide) }}
          onNewTab={(optionId) => { onNewTab(optionId, leaf.id) }}
          primaryNewTab={primaryNewTab}
          newTabOptions={newTabOptions}
          directNewTab={directNewTab}
          getTabIcon={getTabIcon}
          getTabBadge={getTabBadge}
          isTabUnread={isTabUnread}
          isTabClosable={isTabClosable}
          topRightControls={topRightControls}
          getTabRightActions={getTabRightActions}
          onRevealInFileManager={onRevealInFileManager}
          onDropTab={(payload, before) => {
            if (before === null) actions.moveTabToEdge(payload, leaf.id, 'center')
            else actions.moveTabBefore(payload, leaf.id, before)
          }}
        />
      )}
      {leaf.tabs.length > 0 ? (
        <div className={css.paneContent} data-dsh-pane-slot={leaf.id}>
          {leaf.tabs.map(tab => (
            <TabPortalSlot
              key={tab.id}
              tabId={tab.id}
              active={tab.id === activeTab?.id}
              fallback={() => renderTab(tab, tab.id === activeTab?.id, leaf.id)}
            />
          ))}
        </div>
      ) : (
        <PaneEmptyCards
          newTabOptions={primaryNewTab === undefined ? newTabOptions : [primaryNewTab, ...newTabOptions]}
          onNewTab={(optionId) => { onNewTab(optionId, leaf.id) }}
        />
      )}
    </div>
  )
}
