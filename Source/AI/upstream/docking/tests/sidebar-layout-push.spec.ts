/**
 * The layout-push contract is split between the shell (DOM writes),
 * layout-push.ts (the cap and placement) and Panel.tsx (the resize gesture):
 * these source assertions pin the seams a refactor silently breaks — every
 * push rides the shared cap, the keyboard inset extends a keyboard-following
 * PUSH (never the panel's own size), the cap is measured against the visual
 * viewport, and no side is special-cased in the shell.
 */
import { readFileSync } from 'node:fs'
import { describe, expect, it } from 'vitest'

const source = readFileSync('src/client/Sidebar.tsx', 'utf8')
const panel = readFileSync('src/client/dock/Panel.tsx', 'utf8')

describe('Sidebar layout-push integration', () => {
  it('routes every push and every panel size through the shared (combined) cap', () => {
    // Static layout: one combined fit for the drawn sizes, one for the pushes.
    expect(source.match(/fitPanelSizes\(/g)).toHaveLength(1)
    expect(source.match(/panelPushSizes\(/g)).toHaveLength(1)
    // The drag frame: the single-panel cap, held under the combined limit.
    expect(source.match(/panelPushSize\(\{/g)).toHaveLength(1)
    expect(source).toContain('panelSizeLimit(side, state.panels, fittedSizes, dockViewport)')
    expect(source).not.toMatch(/Math\.min\([^)]*innerHeight/)
  })

  it('caps the geometry against the visible height above the keyboard', () => {
    expect(source).toContain('setVisualViewportHeight(Math.max(0, Math.round(vv.height)))')
    expect(source).toContain('visualViewportHeight ?? viewport.height')
    expect(source).toContain('height: layoutViewportHeight')
  })

  it('adds the keyboard inset to a keyboard-following push, not the panel size', () => {
    expect(source.match(/followsKeyboard \? push \+ keyboardInset : push/g)).toHaveLength(1)
    expect(source).not.toContain('size + keyboardInset')
  })

  it('derives panel geometry from PANEL_SIDE_META in Panel.tsx without hardcoding sides', () => {
    expect(panel).not.toMatch(/'(left|right|top|bottom)'/)
  })

  it('clamps every drag frame and double-click reset through the META range and the combined limit', () => {
    expect(panel.match(/clampPanelSize\(side,/g)?.length).toBeGreaterThanOrEqual(1)
    expect(panel).toContain('viewport(), current.limit)')
    expect(panel).toContain('requestAnimationFrame')
    expect(panel).toContain('setPointerCapture')
  })
})
