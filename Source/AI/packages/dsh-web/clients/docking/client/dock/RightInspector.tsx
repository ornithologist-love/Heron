/**
 * Orca-style Right Inspector Drawer: a collapsible, resizable in-flow drawer
 * topped by a compact icon-bar switcher (Files / Git / Tasks / Terminal /
 * SideChat / plugins) aligned flush with the Center Canvas tab strip.
 *
 * Clicking a file in the Files explorer opens it in the Center Canvas rather
 * than replacing the inspector, keeping the tool rail clean and lightweight.
 */
import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type ReactNode } from 'react'
import clsx from 'clsx'
import { Tooltip } from '@deepseek-ai/dsh-client-ui-primitives'
import { PANEL_SIDE_META, type SidebarTab } from '../state.ts'
import { clampPanelSize } from './panel-state.ts'
import { t } from '../locales.ts'
import { TabPortalSlot } from './TabLifecycleHost.tsx'
import css from '../sidebar.module.css'

/** Stable tab id for the right inspector's dedicated file-explorer view. */
export const INSPECTOR_FILES_TAB_ID = 'inspector-files'

export interface RightInspectorTool {
  id: string
  label: string
  icon?: ReactNode
  badge?: ReactNode
  unread?: boolean
  disabled?: boolean
}

function OpenInCenterGlyph() {
  return (
    <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
      <rect x="2" y="2.5" width="12" height="11" rx="2" stroke="currentColor" strokeWidth="1.25" />
      <path d="M9.5 6.5L6 10M6 10H9M6 10V7" stroke="currentColor" strokeWidth="1.25" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  )
}

export interface RightInspectorProps {
  open: boolean
  size: number
  sizeLimit?: number
  panelRef?: (element: HTMLDivElement | null) => void
  onResizeStart: () => void
  onResizeFrame: (size: number) => void
  onResizeEnd: (size: number) => void
  tools: readonly RightInspectorTool[]
  paneId: string
  tabs: readonly SidebarTab[]
  activeTab: SidebarTab | undefined
  onSelectTool: (toolId: string) => void
  onOpenToolInCenter?: (toolId: string) => void
  topRightControls?: ReactNode
  renderTab: (tab: SidebarTab, active: boolean, paneId: string) => ReactNode
}

function viewport() {
  return { width: window.innerWidth, height: window.innerHeight }
}

export function RightInspector(props: RightInspectorProps) {
  const {
    open, size, sizeLimit, panelRef,
    onResizeStart, onResizeFrame, onResizeEnd,
    tools, paneId, tabs, activeTab,
    onSelectTool, onOpenToolInCenter, topRightControls, renderTab,
  } = props
  const meta = PANEL_SIDE_META.right
  const elementRef = useRef<HTMLDivElement | null>(null)
  const [dragging, setDragging] = useState(false)
  const drag = useRef<{ start: number; startSize: number; size: number; limit: number | undefined; frame: number | null; done: boolean } | null>(null)

  const sizeAt = (event: { clientX: number }): number => {
    const current = drag.current!
    return clampPanelSize('right', current.startSize + meta.grow * (event.clientX - current.start), viewport(), current.limit)
  }

  const show = (next: number): void => {
    elementRef.current?.style.setProperty('width', `${next}px`)
    onResizeFrame(next)
  }

  const finish = (event?: { clientX: number }): void => {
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

  useEffect(() => () => {
    const pending = drag.current?.frame
    if (pending !== undefined && pending !== null) cancelAnimationFrame(pending)
  }, [])

  const onPointerDown = (event: ReactPointerEvent<HTMLDivElement>): void => {
    event.preventDefault()
    event.currentTarget.setPointerCapture(event.pointerId)
    drag.current = {
      start: event.clientX,
      startSize: size,
      size,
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

  const activeToolId = activeTab?.type ?? null

  return (
    <div
      ref={(element) => {
        elementRef.current = element
        panelRef?.(element)
      }}
      className={clsx(css.rightInspector, !open && css.rightInspectorClosed)}
      data-dsh-panel="right"
      data-dsh-panel-axis="x"
      data-dsh-panel-inline="true"
      data-dsh-right-panel=""
      data-dsh-right-inspector=""
      data-open={open ? 'true' : undefined}
      data-dragging={dragging || undefined}
      style={{ width: open ? size : 0 }}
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
          const reset = clampPanelSize('right', meta.defaultSize, viewport(), sizeLimit)
          show(reset)
          onResizeEnd(reset)
        }}
      />
      <div className={css.inspectorBar} data-dsh-inspector-bar="">
        <div className={css.inspectorTools} role="tablist" aria-label={t('openToolsMenu')}>
          {tools.map((tool) => {
            const selected = activeToolId === tool.id
            return (
              <Tooltip key={tool.id} label={tool.label} side="bottom" delayMs={350}>
                <button
                  type="button"
                  role="tab"
                  aria-selected={selected}
                  aria-label={tool.label}
                  disabled={tool.disabled === true}
                  className={clsx(css.inspectorIconBtn, selected && css.inspectorIconBtnActive)}
                  data-dsh-inspector-tool={tool.id}
                  data-active={selected ? 'true' : undefined}
                  onClick={() => { onSelectTool(tool.id) }}
                >
                  <span className={css.inspectorIconGlyph}>{tool.icon}</span>
                  {tool.badge !== null && tool.badge !== undefined ? (
                    <span className={css.inspectorBadge}>{tool.badge}</span>
                  ) : tool.unread === true ? (
                    <span className={css.inspectorUnreadDot} aria-label={t('tabUnread')} />
                  ) : null}
                </button>
              </Tooltip>
            )
          })}
        </div>
        <div className={css.inspectorActions}>
          {activeToolId !== null && activeToolId !== 'editor' && onOpenToolInCenter !== undefined && (
            <Tooltip label={t('moveTabToCenter')} side="bottom" delayMs={350}>
              <button
                type="button"
                className={css.inspectorActionBtn}
                data-dsh-inspector-popout=""
                aria-label={t('moveTabToCenter')}
                onClick={() => { onOpenToolInCenter(activeToolId) }}
              >
                <OpenInCenterGlyph />
              </button>
            </Tooltip>
          )}
          {topRightControls}
        </div>
      </div>
      <div className={css.inspectorBody} data-dsh-pane={paneId}>
        {tabs.map((tab) => {
          const isActive = tab.id === activeTab?.id
          return (
            <TabPortalSlot
              key={tab.id}
              tabId={tab.id}
              active={isActive}
              fallback={() => renderTab(tab, isActive, paneId)}
            />
          )
        })}
      </div>
    </div>
  )
}
