/**
 * Layout-push geometry for the four docked panels, read entirely from
 * {@link PANEL_SIDE_META} / {@link PANEL_AXES}.
 *
 * - {@link panelPushSize}: how far ONE open panel pushes the center
 *   conversation column on its side (written to the side's `cssVar`, which
 *   layout.css turns into the column's margin on that side); the column keeps
 *   at least its axis `reserve`, and a closed panel pushes 0. A drag frame
 *   uses it: the dragged size is already held under the combined limit.
 * - {@link panelPushSizes}: every side's push at once, with the COMBINED cap
 *   ({@link fitPanelSizes}): the open panels of one axis share
 *   `viewport − reserve`, shrinking proportionally when they overflow, so two
 *   open panels on one axis can no longer squeeze the column under its
 *   reserve.
 * - {@link panelPlacement}: where a panel sits inside the viewport-sized
 *   panel host, from the column's live geometry. A panel's own edge sits on
 *   the column's MARGIN edge, so it fills exactly the space its push opened.
 *   Corners belong to the {@link CORNER_AXIS} panels (left / right span the
 *   full height, via CSS); a panel on the other axis (top / bottom) spans the
 *   column's BORDER box on its cross edges — exactly the width between the
 *   corner owners, tracking their open/close animation frame by frame.
 */
import {
  PANEL_AXES,
  PANEL_SIDES,
  PANEL_SIDE_META,
  bySide,
  fitPanelSizes,
  type PanelSizeInput,
  type PanelAxis,
  type PanelSide,
  type PanelViewport,
} from './dock/panel-state.ts'

/** The axis whose panels own the corners (span the full cross extent). */
export const CORNER_AXIS: PanelAxis = 'x'

/** The center column's live geometry, as distances from each viewport edge. */
/** One edge of the center column's box (all four exist even though only right and bottom dock). */
export type ColumnEdge = 'left' | 'right' | 'top' | 'bottom'

/** All four column edges, iterated when clearing desktop offsets for narrow drawers. */
export const COLUMN_EDGES: readonly ColumnEdge[] = ['left', 'right', 'top', 'bottom']

/** Narrow-viewport overlay drawer offsets (only lifts above software keyboard). */
export function narrowPanelPlacement(keyboardInset: number): Partial<Record<ColumnEdge, number>> {
  return keyboardInset > 0 ? { bottom: keyboardInset } : {}
}

export interface ColumnGeometry {
  /** Viewport edge → the column's border box edge, px. */
  box: Record<ColumnEdge, number>
  /** The column's current (possibly mid-transition) margin on each side, px. */
  margin: Record<ColumnEdge, number>
}

/** Geometry before the column has been measured: the full viewport, no margins. */
export const UNMEASURED_COLUMN: ColumnGeometry = {
  box: { left: 0, right: 0, top: 0, bottom: 0 },
  margin: { left: 0, right: 0, top: 0, bottom: 0 },
}

export interface PanelPushInput {
  side: PanelSide
  /** Whether the panel is expanded. */
  open: boolean
  /** Committed (or mid-drag) size in px. */
  size: number
  /** Viewport the cap is measured against (visual viewport height when known). */
  viewport: PanelViewport
}

function finiteNonNegative(value: number): number {
  return Number.isFinite(value) ? Math.max(0, value) : 0
}

/** Compute the live layout push of one panel. */
export function panelPushSize(input: PanelPushInput): number {
  if (!input.open) return 0
  const axis = PANEL_AXES[PANEL_SIDE_META[input.side].axis]
  const extent = finiteNonNegative(input.viewport[axis.viewport])
  const max = Math.max(0, extent - Math.min(axis.reserve, extent))
  return Math.min(finiteNonNegative(input.size), max)
}

/**
 * Every side's live layout push under the combined per-axis cap: an open
 * panel pushes its {@link fitPanelSizes} size, a closed one pushes 0.
 */
export function panelPushSizes(
  panels: Readonly<Record<PanelSide, PanelSizeInput>>,
  viewport: PanelViewport,
): Record<PanelSide, number> {
  const fitted = fitPanelSizes(panels, viewport)
  return bySide(side => (panels[side].open ? fitted[side] : 0))
}

/**
 * The inline offsets (keyed by edge, px) placing one panel inside the panel
 * host. `keyboardInset` lifts a `followsKeyboard` side above the software
 * keyboard (its push already includes the inset, so the margin edge would
 * otherwise sit under the keyboard).
 */
export function panelPlacement(
  side: PanelSide,
  column: ColumnGeometry,
  keyboardInset: number,
): Partial<Record<ColumnEdge, number>> {
  const meta = PANEL_SIDE_META[side]
  const own = Math.max(0, column.box[side] - column.margin[side]) + (meta.followsKeyboard ? keyboardInset : 0)
  const placement: Partial<Record<ColumnEdge, number>> = { [side]: own }
  if (meta.axis !== CORNER_AXIS) {
    // The bottom panel spans the column's width: the host navigation on the
    // left and the corner-owning right panel both stay outside it.
    placement.left = column.box.left
    for (const cross of PANEL_SIDES) {
      if (PANEL_SIDE_META[cross].axis === CORNER_AXIS) placement[cross] = column.box[cross]
    }
  }
  return placement
}
