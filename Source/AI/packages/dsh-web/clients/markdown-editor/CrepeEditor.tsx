/// <reference path="./css.d.ts" />
import { useEffect, useRef } from 'react'
import DOMPurify from 'dompurify'
import { CrepeBuilder } from '@milkdown/crepe/builder'
import { blockEdit } from '@milkdown/crepe/feature/block-edit'
import { codeMirror } from '@milkdown/crepe/feature/code-mirror'
import { cursor } from '@milkdown/crepe/feature/cursor'
import { imageBlock } from '@milkdown/crepe/feature/image-block'
import { latex } from '@milkdown/crepe/feature/latex'
import { linkTooltip } from '@milkdown/crepe/feature/link-tooltip'
import { listItem } from '@milkdown/crepe/feature/list-item'
import { placeholder } from '@milkdown/crepe/feature/placeholder'
import { table } from '@milkdown/crepe/feature/table'
import { toolbar } from '@milkdown/crepe/feature/toolbar'
import '@milkdown/crepe/theme/common/style.css'
import frameLightCss from '@milkdown/crepe/theme/frame.css?inline'
import frameDarkCss from '@milkdown/crepe/theme/frame-dark.css?inline'
import type { FileEditorSurfaceProps } from '../docking/client/file-editor-presentation.ts'
import { CREPE_CODE_LANGUAGES } from './code-languages.ts'
import { HERON_CODE_THEME } from './code-theme.ts'
import './heron-md-theme.css'

const SVG_FORBID_TAGS = ['script', 'foreignObject', 'iframe', 'object', 'embed']
const SVG_FORBID_ATTR = ['onload', 'onerror', 'onclick', 'onmouseover', 'onfocus', 'href']

/** Marker attribute carrying one diagram's source on its preview placeholder. */
const MERMAID_SOURCE_ATTR = 'data-mermaid'
/** The class a placeholder carries, and the class a painted diagram carries. */
const MERMAID_CLASS = 'heron-crepe-mermaid'

function sanitizeSvg(source: string): string | null {
  const clean = DOMPurify.sanitize(source, {
    USE_PROFILES: { svg: true, svgFilters: true },
    FORBID_TAGS: SVG_FORBID_TAGS,
    FORBID_ATTR: SVG_FORBID_ATTR,
  }).trim()
  return clean.includes('<svg') ? clean : null
}

/**
 * Encode one diagram source for its placeholder attribute.
 *
 * Crepe's preview panel re-serializes whatever `renderPreview` returns through
 * DOMPurify, and DOMPurify drops an attribute value carrying a `--` sequence.
 * Mermaid's own arrow syntax (`A --> B`) contains one, so the raw source would
 * lose the whole attribute and the diagram could never be painted. Base64's
 * alphabet has no `-`, so the encoded value survives; decoding round-trips
 * through UTF-8 bytes so non-ASCII labels come back intact.
 * @param source - the fenced block body.
 * @returns the encoded attribute value.
 */
function encodeMermaidSource(source: string): string {
  const bytes = new TextEncoder().encode(source)
  let binary = ''
  for (const byte of bytes) binary += String.fromCharCode(byte)
  return btoa(binary)
}

/**
 * Decode a placeholder attribute back to its diagram source.
 * @param encoded - the attribute value written by {@link encodeMermaidSource}.
 * @returns the source, or '' when the value is absent or undecodable.
 */
function decodeMermaidSource(encoded: string | null): string {
  if (encoded === null || encoded === '') return ''
  try {
    const binary = atob(encoded)
    const bytes = Uint8Array.from(binary, char => char.charCodeAt(0))
    return new TextDecoder().decode(bytes)
  } catch {
    return ''
  }
}

function isExternalUrl(href: string): boolean {
  return /^https?:\/\//i.test(href) || /^mailto:/i.test(href)
}

export function CrepeEditor({ value, dark, copyLabel, rendering, onChange, onSave, onFind }: FileEditorSurfaceProps) {
  const hostRef = useRef<HTMLDivElement>(null)
  const onChangeRef = useRef(onChange)
  const onSaveRef = useRef(onSave)
  const renderingRef = useRef(rendering)
  const darkRef = useRef(dark)
  /** The active editor's diagram painter, so a scheme flip can repaint in place. */
  const paintRef = useRef<((force?: boolean) => void) | undefined>(undefined)
  onChangeRef.current = onChange
  onSaveRef.current = onSave
  renderingRef.current = rendering
  darkRef.current = dark

  useEffect(() => {
    const el = hostRef.current
    if (el === null) return
    let disposed = false
    let ready = false
    let lastMarkdown = value
    /** Bumped per paint so a diagram that resolves after its source changed is dropped. */
    let paintGeneration = 0
    /** Placeholders already claimed by an in-flight paint, by source text. */
    const painting = new Set<string>()
    /** Whether a coalesced sweep is already queued for this frame. */
    let sweepQueued = false

    /**
     * Paint every diagram placeholder inside the editor.
     *
     * Crepe owns the preview DOM and copies the placeholder through innerHTML,
     * so the node that lands in the tree is a copy of the one `renderPreview`
     * built — the tree is searched rather than the returned node held on to.
     * The panel also writes that copy on its own schedule, so sweeps are
     * driven by the DOM observer below instead of by a timing guess.
     * Each diagram resolves on its own; one that fails keeps its fence source
     * visible. The attribute stays on a painted node so a scheme flip can
     * render the same source again.
     * @param force - repaint nodes that already carry a diagram.
     */
    const paintMermaid = (force = false): void => {
      const generation = paintGeneration
      for (const node of el.querySelectorAll(`.${MERMAID_CLASS}[${MERMAID_SOURCE_ATTR}]`)) {
        const source = decodeMermaidSource(node.getAttribute(MERMAID_SOURCE_ATTR))
        if (source === '') continue
        if (!force && painting.has(source)) continue
        painting.add(source)
        void renderingRef.current.renderMermaidSvg(source, darkRef.current).then(svg => {
          painting.delete(source)
          if (disposed || generation !== paintGeneration) return
          if (svg === '') return
          // The panel may have replaced the node while the diagram rendered,
          // so paint whichever placeholder still carries this source.
          for (const target of el.querySelectorAll(`.${MERMAID_CLASS}[${MERMAID_SOURCE_ATTR}]`)) {
            if (decodeMermaidSource(target.getAttribute(MERMAID_SOURCE_ATTR)) !== source) continue
            target.innerHTML = svg
            target.classList.add('heron-crepe-mermaid-rendered')
          }
        })
      }
    }

    /** Queue one sweep per frame: the panel writes several nodes per rebuild. */
    const scheduleSweep = (): void => {
      if (sweepQueued || disposed) return
      sweepQueued = true
      requestAnimationFrame(() => {
        sweepQueued = false
        if (!disposed) paintMermaid()
      })
    }

    // The preview panel rebuilds its DOM whenever Crepe re-renders a block, so
    // the sweep follows DOM writes rather than guessing when they happen.
    const observer = new MutationObserver(scheduleSweep)
    observer.observe(el, { childList: true, subtree: true })

    const crepe = new CrepeBuilder({
      root: el,
      defaultValue: value,
    })
      .addFeature(cursor)
      .addFeature(listItem)
      .addFeature(linkTooltip)
      .addFeature(blockEdit)
      .addFeature(placeholder)
      .addFeature(toolbar)
      .addFeature(table)
      .addFeature(imageBlock, {
        proxyDomURL: (url) => renderingRef.current.resolveMedia(url),
      })
      .addFeature(codeMirror, {
        languages: CREPE_CODE_LANGUAGES,
        copyText: copyLabel,
        theme: HERON_CODE_THEME,
        previewOnlyByDefault: true,
        renderPreview: (language, content) => {
          const lang = language.trim().toLowerCase()
          const trimmed = content.trim()
          if (trimmed === '') return null
          if (lang === 'svg') {
            const clean = sanitizeSvg(trimmed)
            if (clean === null) return null
            const wrapper = el.ownerDocument.createElement('div')
            wrapper.className = 'heron-crepe-svg'
            wrapper.innerHTML = clean
            return wrapper
          }
          if (lang === 'mermaid') {
            // Hand Crepe a plain placeholder carrying only the encoded source:
            // its preview panel copies the node through innerHTML, which would
            // erase anything already mounted inside it. The observer paints the
            // copy once the panel has written it into the tree.
            const wrapper = el.ownerDocument.createElement('div')
            wrapper.className = MERMAID_CLASS
            wrapper.setAttribute(MERMAID_SOURCE_ATTR, encodeMermaidSource(trimmed))
            return wrapper
          }
          return null
        },
      })
      .addFeature(latex)

    crepe.on((listener) => {
      listener.markdownUpdated((_ctx, markdown, prevMarkdown) => {
        if (!ready || disposed) return
        if (markdown === prevMarkdown || markdown === lastMarkdown) return
        lastMarkdown = markdown
        onChangeRef.current(markdown)
      })
    })

    void crepe.create().then(() => {
      if (disposed) {
        void crepe.destroy()
        return
      }
      ready = true
      paintMermaid()
    })

    paintRef.current = paintMermaid

    return () => {
      paintRef.current = undefined
      disposed = true
      paintGeneration += 1
      observer.disconnect()
      void crepe.destroy()
    }
    // TextEditor keys this surface on `${path}:${revision}` whenever the document
    // reloads or switches back from source mode.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [value])

  // A scheme flip re-renders the diagrams already on screen: Crepe keeps the
  // SVG markup it was handed, so the new theme has to come from a fresh render.
  // The first run has nothing to repaint.
  const paintedOnce = useRef(false)
  useEffect(() => {
    if (!paintedOnce.current) {
      paintedOnce.current = true
      return
    }
    paintRef.current?.(true)
  }, [dark])

  const handleKeyDown = (event: React.KeyboardEvent<HTMLDivElement>): void => {
    if (event.defaultPrevented || (!event.ctrlKey && !event.metaKey)) return
    const key = event.key.toLowerCase()
    if (key === 's') {
      event.preventDefault()
      onSaveRef.current()
    } else if (key === 'f' && !event.altKey && !event.shiftKey) {
      event.preventDefault()
      onFind()
    }
  }

  const handleClick = (event: React.MouseEvent<HTMLDivElement>): void => {
    const target = event.target instanceof Element ? event.target.closest('a[href]') : null
    if (!(target instanceof HTMLAnchorElement)) return
    const href = target.getAttribute('href')
    if (!href) return
    if (isExternalUrl(href)) {
      if (event.ctrlKey || event.metaKey) {
        event.preventDefault()
        window.open(href, '_blank', 'noopener,noreferrer')
      }
      return
    }
    if (event.ctrlKey || event.metaKey || /\.(?:md|markdown)(?:#.*)?$/i.test(href)) {
      event.preventDefault()
      renderingRef.current.openFile(href)
    }
  }

  return (
    <div
      className={`heron-crepe-host ${dark ? 'heron-crepe-dark' : 'heron-crepe-light'}`}
      onKeyDown={handleKeyDown}
      onClick={handleClick}
    >
      <style>{dark ? frameDarkCss : frameLightCss}</style>
      <div ref={hostRef} />
    </div>
  )
}
