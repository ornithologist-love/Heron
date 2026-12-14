/**
 * Free-floating workbench window (`FloatingDockWindow`):
 *
 * A draggable, resizable floating surface that hosts a full recursive
 * `<DockTree>` inside `[data-dsh-panel-host]`. Tabs inside it are rendered by
 * the same `<TabLifecycleHost>` portal pool as docked panels, so dragging a
 * tab between any docked Panel and any FloatingDockWindow (or splitting inside
 * a floating window) NEVER unmounts CodeMirror, xterm, or SideChat.
 *
 * Interaction model:
 * - Clicking anywhere inside raises the window (`onFocus`).
 * - Dragging the title bar moves the window at rAF cadence (direct DOM writes
 *   mid-drag, single store commit on pointer-up).
 * - Dragging the right, bottom, or bottom-right corner handle resizes smoothly
 *   with pointer capture + rAF batching, clamped to viewport / minSize.
 * - Header provides a quick "Dock back to panel" button (returns all tabs to
 *   the right panel) and a "Close window" button.
 */
import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type ReactNode } from 'react'
import clsx from 'clsx'
import { IconCloseFillRegular, IconPanelLeftOutlineRegular, Tooltip } from '@deepseek-ai/dsh-client-ui-primitives'
import type { DockSide, FloatingWindowState, SidebarState, SidebarTab } from '../state.ts'
import { allPanes, firstPane } from './dock-tree.ts'
import {
  FLOAT_MIN_HEIGHT,
  FLOAT_MIN_WIDTH,
  clampFloatBounds,
} from './float-state.ts'
import { DockTree } from './DockTree.tsx'
import type { WorkbenchActions } from './Pane.tsx'
import type { NewTabOption } from '../TabBar.tsx'
import { useViewportInsetTop } from '../viewport-inset.ts'
import { t } from '../locales.ts'
import css from '../sidebar.module.css'

export interface FloatingDockWindowProps {
  win: FloatingWindowState
  state: SidebarState
  activeSessionId?: string
  newTabOptions: NewTabOption[]
  actions: WorkbenchActions
  onNewTab: (optionId: string, paneId?: string) => void
  onFocus: () => void
  onCommitBounds: (bounds: { x: number; y: number; width: number; height: number }) => void
  onDockBack: (side: DockSide) => void
  onCloseWindow: () => void
  renderTab: (tab: SidebarTab, active: boolean, paneId: string) => ReactNode
  getTabIcon?: (tab: SidebarTab) => ReactNode
  getTabBadge?: (tab: SidebarTab) => ReactNode
  isTabUnread?: (tab: SidebarTab) => boolean
  getTabRightActions?: (tab: SidebarTab, paneId: string) => ReactNode
  onRevealInFileManager?: (path: string) => void
}

type ResizeMode = 'right' | 'bottom' | 'corner'

function windowTitleOf(win: FloatingWindowState): string {
  const panes = allPanes(win.tree)
  const first = firstPane(win.tree)
  const active = first.tabs.find(tab => tab.id === first.active) ?? first.tabs[0]
  const totalTabs = panes.reduce((sum, pane) => sum + pane.tabs.length, 0)
  if (active === undefined) return t('floatingWorkbench')
  return totalTabs > 1 ? `${active.title} (+${totalTabs - 1})` : active.title
}

export function FloatingDockWindow(props: FloatingDockWindowProps) {
  const {
    win, state, activeSessionId, newTabOptions, actions, onNewTab,
    onFocus, onCommitBounds, onDockBack, onCloseWindow,
    renderTab, getTabIcon, getTabBadge, isTabUnread, getTabRightActions, onRevealInFileManager,
  } = props

  const dockBackSide: DockSide = win.originSide !== undefined && state.panels[win.originSide] !== undefined
    ? win.originSide
    : (state.panels.center !== undefined ? 'center' : 'right')
  const dockBackLabel = dockBackSide === 'left'
    ? t('dockBackToLeft')
    : dockBackSide === 'center'
      ? t('dockBackToCenter')
      : t('dockBackToRight')

  const insetTop = useViewportInsetTop()
  const frameRef = useRef<HTMLDivElement | null>(null)
  const [dragging, setDragging] = useState(false)

  const liveBounds = useRef({ x: win.x, y: win.y, width: win.width, height: win.height })
  if (!dragging) {
    liveBounds.current = { x: win.x, y: win.y, width: win.width, height: win.height }
  }

  const moveGesture = useRef<{
    startX: number
    startY: number
    originX: number
    originY: number
    frame: number | null
    done: boolean
  } | null>(null)

  const resizeGesture = useRef<{
    mode: ResizeMode
    startX: number
    startY: number
    originW: number
    originH: number
    frame: number | null
    done: boolean
  } | null>(null)

  const applyFrameStyle = (bounds: { x: number; y: number; width: number; height: number }): void => {
    const el = frameRef.current
    if (el === null) return
    el.style.left = `${bounds.x}px`
    el.style.top = `${bounds.y}px`
    el.style.width = `${bounds.width}px`
    el.style.height = `${bounds.height}px`
  }

  useEffect(() => () => {
    const mf = moveGesture.current?.frame
    if (mf !== undefined && mf !== null) cancelAnimationFrame(mf)
    const rf = resizeGesture.current?.frame
    if (rf !== undefined && rf !== null) cancelAnimationFrame(rf)
  }, [])

  // Title-bar move gesture (window-level pointer listeners so header buttons stay clickable).
  const onTitlePointerDown = (event: ReactPointerEvent<HTMLDivElement>): void => {
    if (event.button !== 0) return
    if (event.target instanceof Element && event.target.closest('button') !== null) return
    event.preventDefault()
    onFocus()
    const startX = event.clientX
    const startY = event.clientY
    const originX = liveBounds.current.x
    const originY = liveBounds.current.y
    moveGesture.current = { startX, startY, originX, originY, frame: null, done: false }
    setDragging(true)

    const update = (clientX: number, clientY: number): void => {
      const clamped = clampFloatBounds({
        x: originX + (clientX - startX),
        y: originY + (clientY - startY),
        width: liveBounds.current.width,
        height: liveBounds.current.height,
      }, { width: window.innerWidth, height: window.innerHeight }, 8 + insetTop)
      liveBounds.current = clamped
      applyFrameStyle(clamped)
    }

    const onMove = (e: PointerEvent): void => {
      const g = moveGesture.current
      if (g === null || g.done) return
      const cx = e.clientX
      const cy = e.clientY
      if (g.frame !== null) cancelAnimationFrame(g.frame)
      g.frame = requestAnimationFrame(() => {
        g.frame = null
        if (!g.done) update(cx, cy)
      })
    }

    const finish = (e?: PointerEvent): void => {
      const g = moveGesture.current
      if (g === null || g.done) return
      g.done = true
      if (g.frame !== null) cancelAnimationFrame(g.frame)
      if (e !== undefined) update(e.clientX, e.clientY)
      moveGesture.current = null
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', finish)
      window.removeEventListener('pointercancel', finish)
      setDragging(false)
      onCommitBounds({ ...liveBounds.current })
    }

    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', finish)
    window.addEventListener('pointercancel', finish)
  }

  // Edge / corner resize gesture (pointer capture on the handle).
  const resizeHandlers = (mode: ResizeMode) => {
    const compute = (clientX: number, clientY: number): { x: number; y: number; width: number; height: number } => {
      const g = resizeGesture.current!
      const nextW = mode === 'bottom' ? g.originW : Math.max(FLOAT_MIN_WIDTH, g.originW + (clientX - g.startX))
      const nextH = mode === 'right' ? g.originH : Math.max(FLOAT_MIN_HEIGHT, g.originH + (clientY - g.startY))
      const maxW = Math.max(FLOAT_MIN_WIDTH, window.innerWidth - liveBounds.current.x - 8)
      const maxH = Math.max(FLOAT_MIN_HEIGHT, window.innerHeight - liveBounds.current.y - 8)
      return {
        x: liveBounds.current.x,
        y: liveBounds.current.y,
        width: Math.round(Math.min(maxW, nextW)),
        height: Math.round(Math.min(maxH, nextH)),
      }
    }

    const finish = (event?: { clientX: number; clientY: number }): void => {
      const g = resizeGesture.current
      if (g === null || g.done) return
      g.done = true
      if (g.frame !== null) cancelAnimationFrame(g.frame)
      if (event !== undefined) {
        liveBounds.current = compute(event.clientX, event.clientY)
        applyFrameStyle(liveBounds.current)
      }
      resizeGesture.current = null
      setDragging(false)
      onCommitBounds({ ...liveBounds.current })
    }

    return {
      onPointerDown: (event: ReactPointerEvent<HTMLDivElement>): void => {
        if (event.button !== 0) return
        event.preventDefault()
        event.stopPropagation()
        onFocus()
        event.currentTarget.setPointerCapture(event.pointerId)
        resizeGesture.current = {
          mode,
          startX: event.clientX,
          startY: event.clientY,
          originW: liveBounds.current.width,
          originH: liveBounds.current.height,
          frame: null,
          done: false,
        }
        setDragging(true)
      },
      onPointerMove: (event: ReactPointerEvent<HTMLDivElement>): void => {
        const g = resizeGesture.current
        if (g === null || !event.currentTarget.hasPointerCapture(event.pointerId)) return
        const cx = event.clientX
        const cy = event.clientY
        if (g.frame !== null) return
        g.frame = requestAnimationFrame(() => {
          g.frame = null
          if (g.done) return
          liveBounds.current = compute(cx, cy)
          applyFrameStyle(liveBounds.current)
        })
      },
      onPointerUp: (event: ReactPointerEvent<HTMLDivElement>): void => {
        if (!event.currentTarget.hasPointerCapture(event.pointerId)) return
        event.currentTarget.releasePointerCapture(event.pointerId)
        finish(event)
      },
      onPointerCancel: (event: ReactPointerEvent<HTMLDivElement>): void => { finish(event) },
      onLostPointerCapture: (): void => { finish() },
    }
  }

  return (
    <div
      ref={frameRef}
      className={clsx(css.floatWindow, dragging && css.floatWindowDragging)}
      data-dsh-float-window={win.id}
      data-dsh-native-browser-occluder=""
      style={{
        left: win.x,
        top: win.y,
        width: win.width,
        height: win.height,
        zIndex: win.zIndex,
      }}
      onPointerDownCapture={() => { onFocus() }}
    >
      <div
        className={css.floatTitleBar}
        data-dsh-float-titlebar={win.id}
        onPointerDown={onTitlePointerDown}
      >
        <span className={css.floatTitle}>{windowTitleOf(win)}</span>
        <div className={css.floatActions}>
          <Tooltip label={dockBackLabel} side="bottom" delayMs={500}>
            <button
              type="button"
              className={css.iconButton}
              data-dsh-float-dock-back={win.id}
              aria-label={dockBackLabel}
              onClick={() => { onDockBack(dockBackSide) }}
            >
              <span className={css.toggleGlyph} style={{ transform: dockBackSide === 'left' ? 'none' : 'scaleX(-1)' }}>
                <IconPanelLeftOutlineRegular size={14} />
              </span>
            </button>
          </Tooltip>
          <Tooltip label={t('closeFloatingWindow')} side="bottom" delayMs={500}>
            <button
              type="button"
              className={css.iconButton}
              data-dsh-float-close={win.id}
              aria-label={t('closeFloatingWindow')}
              onClick={onCloseWindow}
            >
              <IconCloseFillRegular size={14} />
            </button>
          </Tooltip>
        </div>
      </div>
      <div className={css.floatBody}>
        <DockTree
          state={state}
          tree={win.tree}
          activeSessionId={activeSessionId}
          newTabOptions={newTabOptions}
          actions={actions}
          onNewTab={onNewTab}
          renderTab={renderTab}
          getTabIcon={getTabIcon}
          getTabBadge={getTabBadge}
          isTabUnread={isTabUnread}
          getTabRightActions={getTabRightActions}
          onRevealInFileManager={onRevealInFileManager}
        />
      </div>
      <div className={clsx(css.floatHandle, css.floatHandleRight)} data-dsh-float-resize="right" {...resizeHandlers('right')} />
      <div className={clsx(css.floatHandle, css.floatHandleBottom)} data-dsh-float-resize="bottom" {...resizeHandlers('bottom')} />
      <div className={clsx(css.floatHandle, css.floatHandleCorner)} data-dsh-float-resize="corner" {...resizeHandlers('corner')} />
    </div>
  )
}
