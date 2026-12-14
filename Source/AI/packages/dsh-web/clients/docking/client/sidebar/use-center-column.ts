/**
 * Center-column tracking: the docked panels are placed against the app
 * shell's CENTER column (the conversation output + composer). The column is
 * measured directly from the AppFrame's DOM (center-column.ts anchors on the
 * conversation slot host — `main.conversation` on DSH 0.1.5-alpha.2+,
 * `conversation` on alpha.1 — and walks up the transparent
 * `display: contents` slot hosts to the column; layout.css pushes that same
 * node) and reported as {@link ColumnGeometry}: its border box and current
 * margins, as distances from each viewport edge. The shell turns that into
 * every panel's placement (layout-push.ts `panelPlacement`), so the panels
 * track the column's real edges — including the animated margin moves while
 * a panel opens/closes, and DSH's native columns resizing around it; a
 * column that never appears keeps the unmeasured fallback.
 * The geometry lives in a REF (not state): the open/close transition resizes
 * the center column EVERY frame for its duration, and reacting per frame
 * with setState re-renders the whole Sidebar (every mounted tab) at
 * animation cadence — the visible toggle jank (#315). `onMeasure` writes the
 * panels' edges directly (same DOM-write pattern as the resize drag), so the
 * panels still track the column per frame with zero React work;
 * `centerMeasured` flips ONCE to gate the hidden→visible first-paint
 * fallback.
 */
import { useCallback, useEffect, useRef, useState } from 'react'
import { resolveCenterColumn } from '../center-column.ts'
import { UNMEASURED_COLUMN, type ColumnGeometry } from '../layout-push.ts'

function pixels(value: string): number {
  const parsed = parseFloat(value)
  return Number.isFinite(parsed) ? parsed : 0
}

export function useCenterColumn(
  /** Receives every fresh measurement: place the panels from it (stable callback). */
  onMeasure: (geometry: ColumnGeometry) => void,
  /** Re-runs the whole locate/measure chain on change (opening a panel
   *  re-runs the chain: a panel opened before the center column was ever
   *  found must not stay invisible forever). */
  anyPanelOpen: boolean | undefined,
) {
  const columnRef = useRef<ColumnGeometry>(UNMEASURED_COLUMN)
  const [centerMeasured, setCenterMeasured] = useState(false)
  // Refs keep the measure step stable across renders and let it skip work
  // mid-drag: during a resize drag the layout push resizes the center column
  // every frame, and reacting (re-measure → re-place) would re-introduce the
  // drag lag this shell deliberately avoids. The drag places the panels from
  // its own arithmetic, so measurement pauses then.
  const centerColRef = useRef<HTMLElement | null>(null)
  const draggingRef = useRef(false)
  const measureCenter = useCallback((): void => {
    if (draggingRef.current) return
    const col = centerColRef.current
    if (col === null) return
    if (!col.isConnected) {
      // The observed column was detached (HMR re-render swapped the node
      // in place): its rect is stale garbage. Drop the ref — the locate
      // chain re-runs on the next mutation/interval tick and picks up the
      // new column node (issue #248).
      centerColRef.current = null
      return
    }
    const rect = col.getBoundingClientRect()
    const style = getComputedStyle(col)
    const geometry: ColumnGeometry = {
      box: { left: rect.left, right: window.innerWidth - rect.right, top: rect.top, bottom: window.innerHeight - rect.bottom },
      margin: { left: 0, right: 0, top: 0, bottom: 0 },
    }
    for (const edge of ['left', 'right', 'top', 'bottom'] as const) {
      geometry.margin[edge] = pixels(style.getPropertyValue(`margin-${edge}`))
    }
    columnRef.current = geometry
    onMeasure(geometry)
    setCenterMeasured(prev => (prev ? prev : true))
  }, [onMeasure])
  useEffect(() => {
    let disposed = false
    let observer: ResizeObserver | undefined
    // Locate the AppFrame's center column. DSH 0.1.x wraps slot hosts in
    // [data-slot] containers: the conversation slot host (key
    // `main.conversation` on 0.1.5-alpha.2+, `conversation` on alpha.1)
    // sits inside the center column behind transparent `display: contents`
    // slot hosts, so the resolver walks up to the first ancestor that
    // renders a box — no hashed-class or positional dependency
    // (layout.css uses the same anchor). The shell swaps the boot page for
    // the AppFrame only AFTER boot settles, so the first query may miss it.
    // Never give up: watch #root's subtree (the swap and HMR re-renders
    // mutate it) and re-run this locator — querying once and bailing would
    // strand the panel at the zero-size fallback forever (observed: a 1px
    // sliver at the viewport's left edge).
    const locate = (): void => {
      if (disposed) return
      // Hot path (#403): streaming output mutates #root at token cadence.
      // Reuse a still-connected center column and only query after boot/HMR
      // detached the cached node.
      const col = resolveCenterColumn(centerColRef.current)
      if (col === undefined || !col.isConnected) {
        if (centerColRef.current !== null) {
          centerColRef.current.removeAttribute('data-dsh-center-col')
          centerColRef.current = null
          observer?.disconnect()
          observer = undefined
        }
        // No usable column: keep the slow safety net armed — this is the
        // state (boot before the AppFrame exists, HMR swap) that has no other
        // convergence path.
        startRetry()
        return
      }
      // A usable column is cached: the safety net stops. Its window equals the
      // old tick period, so a running table would re-validate on EVERY tick and
      // the query-free fast path could never apply. The two observers above
      // remain the recovery path (a swapped node mutates #root / <html style>).
      stopRetry()
      if (centerColRef.current !== col) {
        // A NEW column node (boot swap, HMR re-render, or a previous locate
        // that found nothing): attach the ResizeObserver to THIS node and
        // measure it once. Same-node size changes are the ResizeObserver's
        // job — no forced measurement here, because a forced
        // getBoundingClientRect per mutation would reflow the shell at
        // mutation cadence. The tag retargets with the ref: layout.css's
        // push rule anchors on [data-dsh-center-col], so exactly the
        // measured node carries it (a stale tag on a swapped-out node would
        // leave the push rule anchorless or doubled).
        centerColRef.current?.removeAttribute('data-dsh-center-col')
        centerColRef.current = col
        col.setAttribute('data-dsh-center-col', '')
        observer?.disconnect()
        observer = new ResizeObserver(measureCenter)
        observer.observe(col)
        measureCenter()
      }
    }
    // Last-resort safety net (issue #248): the slow re-locate runs ONLY while
    // no usable column is cached. It used to run unconditionally every 1.5s,
    // which is exactly CENTER_COLUMN_REVALIDATE_MS — so the cached-node fast
    // path could never apply: every tick fell due the moment it fired and paid
    // the full document selector + computed-style ancestor walk. Now the
    // cached column stops this table, and a detached/missing column starts it
    // again: the no-column state is the one that has no other convergence path
    // (boot before the AppFrame exists, HMR re-renders, #root swaps).
    //
    // `window.setInterval` (not the bare global): the client runs in the
    // browser, where the id is a number — the bare global resolves to Node's
    // Timeout under this tsconfig.
    let retry: number | undefined
    const stopRetry = (): void => {
      if (retry === undefined) return
      window.clearInterval(retry)
      retry = undefined
    }
    const startRetry = (): void => {
      if (retry !== undefined) return
      retry = window.setInterval(locate, 1500)
    }
    locate()
    // rAF-debounce the mutation watchers: #root's subtree changes at chat
    // cadence (streaming turns), and locate() itself must stay cheap.
    let locateFrame: number | null = null
    const scheduleLocate = (): void => {
      if (locateFrame !== null) return
      // Mid-drag every frame writes --dsh-sidebar-* on <html>'s style
      // attribute, which is the mutation this watcher observes — relocating
      // per drag frame is pointless (the center column node cannot change
      // while the pointer is captured) and adds locator work to every
      // frame's budget (#315). The slow safety net still covers any node
      // swap that somehow lands mid-drag.
      if (draggingRef.current) return
      locateFrame = requestAnimationFrame(() => {
        locateFrame = null
        locate()
      })
    }
    const watcher = new MutationObserver(scheduleLocate)
    const root = document.getElementById('root')
    if (root !== null) watcher.observe(root, { childList: true, subtree: true })
    // The layout push writes --dsh-sidebar-* on <html>. A HMR re-activation
    // clears those variables on teardown and re-writes them on setup — and
    // that is also the moment the shell may have re-created the center
    // column under a REUSED #root child (React swaps nodes in place, so
    // #root's childList never changes and the watcher above never fires).
    // Watching <html>'s style attribute catches that re-sync: the push
    // rewrite re-locates and re-measures, so the panels recover
    // instead of staying hidden on a stale {0,0} center rect.
    const htmlStyleWatcher = new MutationObserver(scheduleLocate)
    htmlStyleWatcher.observe(document.documentElement, { attributes: true, attributeFilter: ['style'] })
    return () => {
      disposed = true
      if (locateFrame !== null) cancelAnimationFrame(locateFrame)
      stopRetry()
      observer?.disconnect()
      watcher.disconnect()
      htmlStyleWatcher.disconnect()
      centerColRef.current?.removeAttribute('data-dsh-center-col')
      centerColRef.current = null
    }
    // Opening a panel re-runs the whole locate/measure chain: a
    // panel opened before the center column was ever found must not stay
    // invisible forever (the HMR recovery path depends on the observers
    // above, this is the belt-and-braces retry for the open moment itself).
  }, [measureCenter, anyPanelOpen])

  return { centerColRef, columnRef, centerMeasured, measureCenter, draggingRef }
}
