/**
 * The layout push of every docked panel is capped so the conversation column
 * keeps its axis reserve (`PANEL_AXES[axis].reserve`, read through
 * `PANEL_SIDE_META`) after the panel claims its size. A stale persisted size
 * (or a cap at the full viewport) would squeeze the column to nothing, and a
 * closed panel pushes 0. `panelPlacement` puts each panel against the column's
 * live geometry: own edge on the margin edge, corners owned by the right panel.
 */
import { describe, expect, it } from 'vitest'
import { PANEL_AXES, PANEL_SIDES, PANEL_SIDE_META } from '../src/client/dock/panel-state.ts'
import { panelPlacement, panelPushSize, type ColumnGeometry } from '../src/client/layout-push.ts'

const viewport = { width: 1200, height: 800 }

describe('panelPushSize', () => {
  it.each(PANEL_SIDES)('pushes nothing while the %s panel is collapsed', (side) => {
    expect(panelPushSize({ side, open: false, size: 400, viewport })).toBe(0)
  })

  it.each(PANEL_SIDES)('caps an oversize %s panel so the column keeps its axis reserve', (side) => {
    const axis = PANEL_AXES[PANEL_SIDE_META[side].axis]
    const push = panelPushSize({ side, open: true, size: 10_000, viewport })
    expect(push).toBe(viewport[axis.viewport] - axis.reserve)
  })

  it('passes a size that fits through unchanged', () => {
    expect(panelPushSize({ side: 'left', open: true, size: 260, viewport })).toBe(260)
    expect(panelPushSize({ side: 'right', open: true, size: 300, viewport })).toBe(300)
  })

  it('pushes 0 when the viewport is already smaller than the reserve', () => {
    expect(panelPushSize({ side: 'left', open: true, size: 260, viewport: { width: 200, height: 800 } })).toBe(0)
    expect(panelPushSize({ side: 'right', open: true, size: 220, viewport: { width: 200, height: 800 } })).toBe(0)
  })

  it('treats non-finite input as nothing to push', () => {
    expect(panelPushSize({ side: 'left', open: true, size: Number.POSITIVE_INFINITY, viewport: { width: Number.NaN, height: 800 } })).toBe(0)
    expect(panelPushSize({ side: 'right', open: true, size: Number.NaN, viewport })).toBe(0)
  })
})

describe('panelPlacement', () => {
  // A column pushed 260 from the left and 300 from the right, inside an app
  // frame whose host navigation leaves 240px on the left.
  const column: ColumnGeometry = {
    box: { left: 500, right: 300, top: 0, bottom: 0 },
    margin: { left: 260, right: 300, top: 0, bottom: 0 },
  }

  it('anchors each panel\'s own edge on the column margin edge', () => {
    expect(panelPlacement('right', column, 0)).toEqual({ right: 0 })
    expect(panelPlacement('left', column, 0)).toEqual({ left: 240 })
  })

  it('does not shift horizontal drawers for software keyboard inset', () => {
    expect(panelPlacement('left', column, 30).left).toBe(240)
    expect(panelPlacement('right', column, 30).right).toBe(0)
  })
})
