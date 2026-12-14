/**
 * Docked workbench panel (`Panel`), one per {@link PANEL_SIDES} entry.
 *
 * Every side-specific value comes from {@link PANEL_SIDE_META}: the axis the
 * size runs along, which edge carries the resize strip, its clamp range and
 * the layout variable it pushes; the shell adds `sizeLimit`, the combined
 * per-axis cap (the dragged panel yields to the open panel across the
 * column). The resize gesture is self-contained:
 * pointer capture on the strip, per-frame (rAF) direct DOM writes of the
 * panel size and the push variable — zero React renders mid-drag — and one
 * store commit on release (or on an interrupted capture).
 */
import { useEffect, useRef, useState, type CSSProperties, type PointerEvent as ReactPointerEvent, type ReactNode } from 'react'
import clsx from 'clsx'
import { IconCloseFillRegular, Tooltip } from '@deepseek-ai/dsh-client-ui-primitives'
import type { DockTreeNode, SidebarState, SidebarTab } from '../state.ts'
import type { NewTabOption } from '../TabBar.tsx'
import { DockTree } from './DockTree.tsx'
import type { WorkbenchActions } from './Pane.tsx'
import { PANEL_AXES, PANEL_SIDE_META, clampPanelSize, type PanelSide, type PanelViewport } from './panel-state.ts'
import { t } from '../locales.ts'
import css from '../sidebar.module.css'

/** The live resize gesture a Panel reports to its shell. */
export interface PanelResizeHooks {
  /** A drag started (the shell pauses column measurement, drops transitions). */
  onResizeStart: () => void
  /** One frame of the drag: the clamped size about to be shown (write the push here). */
  onResizeFrame: (size: number) => void
  /** The drag ended (released or interrupted) on `size`: commit it. */
  onResizeEnd: (size: number) => void
}

export interface PanelProps extends PanelResizeHooks {
  side: PanelSide
  open: boolean
  /** In-flow desktop drawer mode (mounted inside SessionWorkbench 3-column body). */
  inline?: boolean
  /** Active conversation id (highlights live conversation tabs). */
  activeSessionId?: string
  /** The size the panel is drawn at (the drag's starting point). */
  size: number
  /**
   * Upper bound a drag may reach on top of the META range: the space the
   * axis's other open panels leave the center column's reserve
   * (`panelSizeLimit`). Omitted = the single-panel cap only.
   */
  sizeLimit?: number
  /** Receives the panel element (the shell places it per frame). */
  panelRef?: (element: HTMLDivElement | null) => void
  /** Inline geometry: the sized dimension plus the placement offsets. */
  style?: CSSProperties
  onCollapse: () => void
  state: SidebarState
  tree: DockTreeNode
  newTabOptions: NewTabOption[]
  actions: WorkbenchActions
  onNewTab: (optionId: string, paneId?: string) => void
  renderTab: (tab: SidebarTab, active: boolean, paneId: string) => ReactNode
  getTabIcon?: (tab: SidebarTab) => ReactNode
  getTabBadge?: (tab: SidebarTab) => ReactNode
  isTabUnread?: (tab: SidebarTab) => boolean
  getTabRightActions?: (tab: SidebarTab, paneId: string) => ReactNode
  onRevealInFileManager?: (path: string) => void
}

function viewport(): PanelViewport {
  return { width: window.innerWidth, height: window.innerHeight }
}

export function Panel(props: PanelProps) {
  const {
    side, open, inline = false, activeSessionId, size, sizeLimit, panelRef, style, onCollapse,
    onResizeStart, onResizeFrame, onResizeEnd,
    state, tree, newTabOptions, actions, onNewTab, renderTab,
    getTabIcon, getTabBadge, isTabUnread, getTabRightActions, onRevealInFileManager,
  } = props
  const meta = PANEL_SIDE_META[side]
  const dimension = PANEL_AXES[meta.axis].viewport
  const elementRef = useRef<HTMLDivElement | null>(null)
  const [dragging, setDragging] = useState(false)
  /** The gesture's origin, the latest clamped size, and the pending frame. */
  const drag = useRef<{ start: number; startSize: number; size: number; limit: number | undefined; frame: number | null; done: boolean } | null>(null)

  const sizeAt = (event: { clientX: number; clientY: number }): number => {
    const current = drag.current!
    const coordinate = meta.axis === 'x' ? event.clientX : event.clientY
    return clampPanelSize(side, current.startSize + meta.grow * (coordinate - current.start), viewport(), current.limit)
  }

  const show = (next: number): void => {
    elementRef.current?.style.setProperty(dimension, `${next}px`)
    onResizeFrame(next)
  }

  const finish = (event?: { clientX: number; clientY: number }): void => {
    const current = drag.current
    if (current === null || current.done) return
    current.done = true
    if (current.frame !== null) cancelAnimationFrame(current.frame)
    const final = event === undefined ? current.size : sizeAt(event)
    show(final)
    drag.current = null
    setDragging(false)
    onResizeEnd(final)
  }

  // An unmount mid-drag must not leave a frame queued against a dead node.
  useEffect(() => () => {
    const pending = drag.current?.frame
    if (pending !== undefined && pending !== null) cancelAnimationFrame(pending)
  }, [])

  const onPointerDown = (event: ReactPointerEvent<HTMLDivElement>): void => {
    event.preventDefault()
    event.currentTarget.setPointerCapture(event.pointerId)
    drag.current = {
      start: meta.axis === 'x' ? event.clientX : event.clientY,
      startSize: size,
      size,
      // Frozen at pointer-down: the other panels do not move during the drag.
      limit: sizeLimit,
      frame: null,
      done: false,
    }
    setDragging(true)
    onResizeStart()
  }

  const onPointerMove = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const current = drag.current
    if (current === null || !event.currentTarget.hasPointerCapture(event.pointerId)) return
    current.size = sizeAt(event)
    if (current.frame !== null) return
    current.frame = requestAnimationFrame(() => {
      current.frame = null
      if (!current.done) show(current.size)
    })
  }

  const onPointerUp = (event: ReactPointerEvent<HTMLDivElement>): void => {
    if (!event.currentTarget.hasPointerCapture(event.pointerId)) return
    event.currentTarget.releasePointerCapture(event.pointerId)
    finish(event)
  }

  return (
    <div
      ref={(element) => {
        elementRef.current = element
        panelRef?.(element)
      }}
      className={clsx(
        css.panel,
        inline && css.panelInline,
        !open && (inline ? css.panelInlineHidden : css.panelHidden),
      )}
      data-dsh-panel={side}
      data-dsh-panel-axis={meta.axis}
      data-dsh-panel-inline={inline ? 'true' : undefined}
      {...{ [`data-dsh-${side}-panel`]: '' }}
      style={inline
        ? { ...style, width: open ? size : 0 }
        : { ...style, ['--dsh-panel-slide' as string]: meta.slide }}
      data-dragging={dragging || undefined}
      aria-hidden={!open || undefined}
    >
      <div
        className={clsx(css.panelResize, dragging && css.panelResizeActive)}
        data-handle={meta.handle}
        onPointerDown={onPointerDown}
        onPointerMove={onPointerMove}
        onPointerUp={onPointerUp}
        onPointerCancel={(event) => { finish(event) }}
        onLostPointerCapture={() => { finish() }}
        onDoubleClick={() => {
          const reset = clampPanelSize(side, meta.defaultSize, viewport(), sizeLimit)
          show(reset)
          onResizeEnd(reset)
        }}
      />
      {!inline && (
        <Tooltip label={t(meta.collapseLabel)} side="bottom" delayMs={500}>
          <button
            type="button"
            className={css.panelClose}
            aria-label={t(meta.collapseLabel)}
            onClick={onCollapse}
          >
            <IconCloseFillRegular size={14} />
          </button>
        </Tooltip>
      )}
      <div className={css.panelBody}>
        <DockTree
          state={state}
          tree={tree}
          side={side}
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
    </div>
  )
}
