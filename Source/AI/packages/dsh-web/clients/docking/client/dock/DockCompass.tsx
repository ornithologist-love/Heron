/**
 * AvalonDock-style 5-way docking compass (`DockCompass`):
 *
 * Rendered centered over the hovered `PaneView` while a tab is dragged, giving
 * crisp, unmistakable drop affordances for `left`, `right`, `up`, `down`, and
 * `center` (merge into pane). The compass itself is `pointer-events: none`
 * visually while the Pane's native DOM dragover/drop handler resolves both:
 *   1. Direct hit on a compass arm (`[data-dsh-compass-zone]`) — exact 1:1
 *      AvalonDock docking precision even in small panes.
 *   2. Fallback edge-band heuristic (`zoneAt`) when dragging anywhere else in
 *      the pane body.
 *
 * Skin contract: 100% DSH semantic tokens (`--dsw-alias-*`, `--dsw-shadow-lv2`),
 * zero hardcoded color literals.
 */
import clsx from 'clsx'
import type { DropZone } from '../state.ts'
import css from '../sidebar.module.css'

const ARMS: ReadonlyArray<{ zone: DropZone; slot: string }> = [
  { zone: 'up', slot: css.compassUp! },
  { zone: 'left', slot: css.compassLeft! },
  { zone: 'center', slot: css.compassCenter! },
  { zone: 'right', slot: css.compassRight! },
  { zone: 'down', slot: css.compassDown! },
]

/** Small geometric glyph indicating which region of the pane the arm docks into. */
function ArmGlyph(props: { zone: DropZone }) {
  const { zone } = props
  if (zone === 'center') {
    return (
      <svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true">
        <rect x="2" y="2" width="10" height="10" rx="1.5" fill="none" stroke="currentColor" strokeWidth="1.25" />
        <rect x="4.25" y="4.25" width="5.5" height="5.5" rx="0.75" fill="currentColor" />
      </svg>
    )
  }
  const fillRect = zone === 'left'
    ? { x: 2, y: 2, width: 4.5, height: 10 }
    : zone === 'right'
      ? { x: 7.5, y: 2, width: 4.5, height: 10 }
      : zone === 'up'
        ? { x: 2, y: 2, width: 10, height: 4.5 }
        : { x: 2, y: 7.5, width: 10, height: 4.5 }
  return (
    <svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true">
      <rect x="2" y="2" width="10" height="10" rx="1.5" fill="none" stroke="currentColor" strokeWidth="1.25" />
      <rect {...fillRect} rx="0.75" fill="currentColor" />
    </svg>
  )
}

/** Hit-test a pointer position against the rendered compass arm elements inside `paneEl`. */
export function compassZoneAtPoint(clientX: number, clientY: number, paneEl: HTMLElement): DropZone | null {
  const arms = paneEl.querySelectorAll<HTMLElement>('[data-dsh-compass-zone]')
  for (const arm of arms) {
    const rect = arm.getBoundingClientRect()
    if (rect.width === 0 || rect.height === 0) continue
    if (clientX >= rect.left && clientX <= rect.right && clientY >= rect.top && clientY <= rect.bottom) {
      const zone = arm.getAttribute('data-dsh-compass-zone') as DropZone | null
      if (zone !== null) return zone
    }
  }
  return null
}

/** 5-way AvalonDock compass centered over the active drop target pane. */
export function DockCompass(props: { activeZone: DropZone }) {
  const { activeZone } = props
  return (
    <div className={css.dockCompass} data-dsh-dock-compass="" aria-hidden="true">
      <div className={css.dockCompassCross}>
        {ARMS.map(({ zone, slot }) => (
          <div
            key={zone}
            className={clsx(css.compassArm, slot, activeZone === zone && css.compassArmActive)}
            data-dsh-compass-zone={zone}
            data-active={activeZone === zone ? 'true' : undefined}
          >
            <ArmGlyph zone={zone} />
          </div>
        ))}
      </div>
    </div>
  )
}
