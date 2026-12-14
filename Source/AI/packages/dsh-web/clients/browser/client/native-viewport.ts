import type { BrowserBounds, NativeBrowserBridge } from './bridge.ts'

const overlays = [
  'dialog[open]', '[role="dialog"]', '[role="alertdialog"]', '[role="menu"]', '[role="listbox"]', '[role="tooltip"]',
  '[popover]:popover-open', '[data-dsh-native-browser-occluder]',
].join(', ')

function isOccluded(host: HTMLElement, rect: DOMRect): boolean {
  for (const overlay of document.querySelectorAll(overlays)) {
    if (overlay.contains(host) || host.contains(overlay) || !overlay.checkVisibility({ visibilityProperty: true })) continue
    if (overlay.getAttribute('aria-modal') === 'true') return true
    const box = overlay.getBoundingClientRect()
    const left = Math.max(rect.left, box.left), right = Math.min(rect.right, box.right)
    const top = Math.max(rect.top, box.top), bottom = Math.min(rect.bottom, box.bottom)
    if (right <= left || bottom <= top) continue
    for (const element of document.elementsFromPoint((left + right) / 2, (top + bottom) / 2)) {
      if (overlay.contains(element)) return true
      if (host.contains(element)) break
    }
    if (getComputedStyle(overlay).pointerEvents === 'none') return true
  }
  return false
}

export function mountNativeViewport(host: HTMLElement, tabId: string, bridge: NativeBrowserBridge): () => void {
  host.dataset.sidebarBrowserNative = ''
  let last: { visible: boolean; bounds: BrowserBounds } | undefined
  let frame: number | undefined
  let inView = true
  let dragging = false

  const publish = (rect: DOMRect, visible: boolean): void => {
    const bounds = { x: rect.x, y: rect.y, width: rect.width, height: rect.height, dpr: window.devicePixelRatio }
    if (last?.visible === visible && (!visible || Object.keys(bounds).every(key => {
      const dimension = key as keyof BrowserBounds
      return last?.bounds[dimension] === bounds[dimension]
    }))) return
    last = { visible, bounds }
    bridge.send({ tabId, action: 'layout', visible, bounds })
  }
  const hide = (): void => { publish(host.getBoundingClientRect(), false) }
  const measure = (): void => {
    frame = undefined
    const rect = host.getBoundingClientRect()
    publish(rect, inView && !dragging && !document.hidden && !host.hasAttribute('data-browser-hidden')
      && host.checkVisibility({ opacityProperty: true, visibilityProperty: true, contentVisibilityAuto: true })
      && rect.width > 0 && rect.height > 0 && !isOccluded(host, rect))
  }
  const schedule = (): void => { frame ??= window.requestAnimationFrame(measure) }
  const resize = new ResizeObserver(schedule)
  resize.observe(host)
  const intersection = new IntersectionObserver(([entry]) => {
    inView = (entry?.intersectionRatio ?? 0) >= 0.995
    schedule()
  }, { threshold: [0, 0.995, 1] })
  intersection.observe(host)
  const mutation = new MutationObserver(schedule)
  mutation.observe(document.body, { subtree: true, childList: true, attributes: true,
    attributeFilter: ['aria-hidden', 'aria-modal', 'class', 'data-browser-hidden', 'data-dsh-native-browser-occluder', 'hidden', 'open', 'role', 'style'] })
  const events = ['resize', 'scroll', 'toggle', 'transitionend', 'animationend'] as const
  for (const event of events) window.addEventListener(event, schedule, true)
  const visibility = (): void => { if (document.hidden) hide(); else schedule() }
  document.addEventListener('visibilitychange', visibility)
  // Hide the native child while Docking owns a drag gesture.
  const dragStart = (event: Event): void => {
    if (event.defaultPrevented) return
    dragging = true
    hide()
  }
  const dragEnd = (): void => {
    if (!dragging) return
    dragging = false
    schedule()
  }
  window.addEventListener('dragstart', dragStart)
  window.addEventListener('dragend', dragEnd, true)
  window.addEventListener('drop', dragEnd, true)
  window.addEventListener('blur', dragEnd)
  let dpr: MediaQueryList
  const watchDpr = (): void => {
    dpr = window.matchMedia(`(resolution: ${window.devicePixelRatio}dppx)`)
    dpr.addEventListener('change', dprChanged, { once: true })
  }
  const dprChanged = (): void => { watchDpr(); schedule() }
  watchDpr()
  schedule()
  return () => {
    if (frame !== undefined) window.cancelAnimationFrame(frame)
    resize.disconnect()
    intersection.disconnect()
    mutation.disconnect()
    dpr.removeEventListener('change', dprChanged)
    for (const event of events) window.removeEventListener(event, schedule, true)
    document.removeEventListener('visibilitychange', visibility)
    window.removeEventListener('dragstart', dragStart)
    window.removeEventListener('dragend', dragEnd, true)
    window.removeEventListener('drop', dragEnd, true)
    window.removeEventListener('blur', dragEnd)
    delete host.dataset.sidebarBrowserNative
    hide()
  }
}
