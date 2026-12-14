/** Content-sized label collapse for the composer's two control groups. */

/** Collapse steps in order: the model text yields first, then the permission text. */
const COMPACT_STEPS = ['data-model-compact', 'data-permission-compact'] as const

/** Sub-pixel rounding allowance so a row that exactly fits never reads as overflowing. */
const FIT_TOLERANCE = 1

/**
 * Collapse control labels only when the expanded controls cannot share a line.
 * The model text collapses first; the permission text collapses only when the
 * row still overflows with the model compact. Occupants consume the row's
 * inherited display variables; wrapping remains available when even the icons
 * cannot fit. Each notification is measured synchronously.
 * @param row - Composer control row with its leading and trailing groups.
 * @returns Disconnect the layout observers and font listener.
 */
export function observeControlRow(row: HTMLElement): () => void {
  const overflows = (): boolean => {
    const style = getComputedStyle(row)
    const available = row.getBoundingClientRect().width
      - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight)
    const widths = Array.from(row.children, child => child.getBoundingClientRect().width)
      .filter(width => width > 0)
    const needed = widths.reduce((sum, width) => sum + width, 0)
      + Math.max(0, widths.length - 1) * parseFloat(style.columnGap)
    return needed > available + FIT_TOLERANCE
  }
  const measure = (): void => {
    // Always measure expanded demand, including text changed while collapsed.
    for (const step of COMPACT_STEPS) row.removeAttribute(step)
    for (const step of COMPACT_STEPS) {
      if (!overflows()) return
      row.setAttribute(step, '')
    }
  }
  const resize = new ResizeObserver(measure)
  resize.observe(row)
  for (const child of row.children) resize.observe(child)
  const mutation = new MutationObserver(measure)
  mutation.observe(row, {
    subtree: true, childList: true, characterData: true,
    attributes: true, attributeFilter: ['hidden'],
  })
  const fonts = document.fonts
  fonts.addEventListener('loadingdone', measure)
  measure()
  return () => {
    resize.disconnect()
    mutation.disconnect()
    fonts.removeEventListener('loadingdone', measure)
  }
}
