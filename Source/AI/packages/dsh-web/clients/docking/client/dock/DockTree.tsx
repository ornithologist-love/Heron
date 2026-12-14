/**
 * Recursive DockTree view component (`DockTreeView` / `Workbench`).
 *
 * Renders `DockSplitNode` (row/col flex layout with frame-batched draggable
 * dividers) and `DockPaneNode` (`PaneView`).
 */
import { Fragment, useEffect, useRef, useState, type ReactNode } from 'react'
import clsx from 'clsx'
import type { DockSide, DockTreeNode, SidebarState, SidebarTab } from '../state.ts'
import type { NewTabOption } from '../TabBar.tsx'
import { createFrameBatcher } from '../frame-batcher.ts'
import { PaneView, type WorkbenchActions } from './Pane.tsx'
import css from '../sidebar.module.css'

/** One divider: pointer-capture drag translating px deltas into fractions. */
export function Divider(props: { dir: 'row' | 'col'; onResize: (deltaFrac: number) => void }) {
  const { dir, onResize } = props
  const last = useRef({ x: 0, y: 0, size: 0 })
  const [dragging, setDragging] = useState(false)
  const pendingDelta = useRef(0)
  const batcher = useRef(createFrameBatcher()).current
  useEffect(() => () => batcher.dispose(), [batcher])

  return (
    <div
      className={clsx(css.divider, dir === 'row' ? css.dividerRow : css.dividerCol, dragging && css.dividerActive)}
      onPointerDown={(event) => {
        event.preventDefault()
        event.currentTarget.setPointerCapture(event.pointerId)
        const box = event.currentTarget.parentElement?.getBoundingClientRect()
        last.current = {
          x: event.clientX,
          y: event.clientY,
          size: box === undefined ? 1 : (dir === 'row' ? box.width : box.height),
        }
        setDragging(true)
      }}
      onPointerMove={(event) => {
        if (!event.currentTarget.hasPointerCapture(event.pointerId)) return
        const delta = dir === 'row' ? event.clientX - last.current.x : event.clientY - last.current.y
        pendingDelta.current += delta
        batcher.schedule(() => {
          const accumulated = pendingDelta.current
          pendingDelta.current = 0
          if (accumulated !== 0) onResize(accumulated / Math.max(1, last.current.size))
        })
        last.current.x = event.clientX
        last.current.y = event.clientY
      }}
      onPointerUp={(event) => {
        if (!event.currentTarget.hasPointerCapture(event.pointerId)) return
        batcher.flushNow()
        event.currentTarget.releasePointerCapture(event.pointerId)
        setDragging(false)
      }}
    />
  )
}

function NodeView(props: {
  node: DockTreeNode
  state: SidebarState
  side?: DockSide
  activeSessionId?: string
  sessionTabs?: boolean
  hideTabBar?: boolean
  topRightControls?: ReactNode
  isTabClosable?: (tab: SidebarTab) => boolean
  primaryNewTab?: NewTabOption
  newTabOptions: NewTabOption[]
  actions: WorkbenchActions
  onNewTab: (optionId: string, paneId: string) => void
  renderTab: (tab: SidebarTab, active: boolean, paneId: string) => ReactNode
  getTabIcon?: (tab: SidebarTab) => ReactNode
  getTabBadge?: (tab: SidebarTab) => ReactNode
  isTabUnread?: (tab: SidebarTab) => boolean
  getTabRightActions?: (tab: SidebarTab, paneId: string) => ReactNode
  onRevealInFileManager?: (path: string) => void
}) {
  const {
    node, state, side, activeSessionId, sessionTabs, hideTabBar, topRightControls, isTabClosable,
    primaryNewTab, newTabOptions, actions, onNewTab, renderTab,
    getTabIcon, getTabBadge, getTabRightActions, onRevealInFileManager, isTabUnread,
  } = props
  if (node.kind === 'leaf') {
    return (
      <PaneView
        leaf={node}
        side={side}
        canMoveToCenter={state.panels.center !== undefined}
        activeSessionId={activeSessionId}
        focused={node.id === state.activePane}
        directNewTab={sessionTabs && primaryNewTab === undefined}
        hideTabBar={hideTabBar}
        topRightControls={topRightControls}
        isTabClosable={isTabClosable}
        primaryNewTab={primaryNewTab}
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
    )
  }
  const isRow = node.dir === 'row'
  return (
    <div className={clsx(css.split, isRow ? css.splitRow : css.splitCol)}>
      {node.children.map((child, index) => (
        <Fragment key={child.id}>
          {index > 0 && (
            <Divider
              dir={node.dir}
              onResize={(deltaFrac) => { actions.resizeSplit(node.id, index - 1, deltaFrac) }}
            />
          )}
          <div
            className={css.splitChild}
            style={{ flexGrow: node.sizes[index], flexBasis: 0, minWidth: 0, minHeight: 0 }}
          >
            <NodeView
              node={child}
              state={state}
              side={side}
              activeSessionId={activeSessionId}
              sessionTabs={sessionTabs}
              hideTabBar={false}
              topRightControls={(isRow ? index === node.children.length - 1 : index === 0) ? topRightControls : undefined}
              isTabClosable={isTabClosable}
              primaryNewTab={primaryNewTab}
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
        </Fragment>
      ))}
    </div>
  )
}

export interface DockTreeProps {
  state: SidebarState
  tree: DockTreeNode
  side?: DockSide
  activeSessionId?: string
  sessionTabs?: boolean
  hideTabBar?: boolean
  topRightControls?: ReactNode
  isTabClosable?: (tab: SidebarTab) => boolean
  primaryNewTab?: NewTabOption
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

/** The recursive split-tree workbench filling a Panel body. */
export function DockTree(props: DockTreeProps) {
  const {
    state, tree, side, activeSessionId, sessionTabs, hideTabBar, topRightControls, isTabClosable,
    primaryNewTab, newTabOptions, actions, onNewTab, renderTab,
    getTabIcon, getTabBadge, getTabRightActions, onRevealInFileManager, isTabUnread,
  } = props
  return (
    <div className={css.workbench}>
      <NodeView
        node={tree}
        state={state}
        side={side}
        activeSessionId={activeSessionId}
        sessionTabs={sessionTabs}
        hideTabBar={hideTabBar}
        topRightControls={topRightControls}
        isTabClosable={isTabClosable}
        primaryNewTab={primaryNewTab}
        newTabOptions={newTabOptions}
        actions={actions}
        onNewTab={(optionId, paneId) => { onNewTab(optionId, paneId) }}
        renderTab={renderTab}
        getTabIcon={getTabIcon}
        getTabBadge={getTabBadge}
        isTabUnread={isTabUnread}
        getTabRightActions={getTabRightActions}
        onRevealInFileManager={onRevealInFileManager}
      />
    </div>
  )
}
