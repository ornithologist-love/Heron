/* Related section (`./other.md) */
import { maskCodeRegions } from './markdown-code.ts'
import { normalizeLocalPath } from './markdown-images.ts'
import { isAbsolutePath } from './paths.ts'

/** Vertical breathing room above a jumped-to heading (px). */
const SCROLL_TOP_PADDING = 8

/** How long a parked cross-file fragment stays eligible (ms). A click whose
 *  open never lands must not make an unrelated later open of the same file
 *  jump; the newest click for a key always replaces the previous one. */
const PENDING_TTL_MS = 15_000

/** The fragment separator this module writes into a source destination
 *  (`%23` = an encoded `#`) so a heading fragment survives the host's parser. */
const ENCODED_HASH = '%23'

/** What a clicked link inside a plugin markdown surface resolves to. */
export type MarkdownAnchorTarget =
  | {
    /** A fragment of the SAME document: scroll the preview's own scroller. */
    kind: 'same-page'
    /** The percent-decoded fragment (`''` for a bare `#` — the document top). */
    fragment: string
  }
  | {
    /** A markdown file to open in the sidebar. */
    kind: 'file'
    /** Absolute target path (`.`/`..` collapsed), or the cwd-relative spelling
     *  when the surface has no base to resolve against. */
    path: string
    /** The percent-decoded fragment to land on once the file has rendered. */
    fragment: string
  }

/** A URL scheme (`https:`, `mailto:`, `data:`). */
const SCHEME_RE = /^[a-z][a-z0-9+.-]*:/i
/** A Windows drive prefix: `C:\x.md` matches {@link SCHEME_RE} but is a path. */
const DRIVE_RE = /^[A-Za-z]:[\\/]/
/** The extensions a markdown link may claim (this batch claims markdown only —
 *  a `.txt`/`.png`/`.ts` link keeps the browser's own behavior). */
const MARKDOWN_EXT_RE = /\.(?:md|markdown)$/i
/** The host's own fragment grammar for a line destination (`#L24`, `#L24-L30`). */
const HOST_LINE_FRAGMENT_RE = /^L[1-9]\d*(?:-L[1-9]\d*)?$/

/** Whether a fragment is the host's line destination rather than an anchor. */
export function isHostLineFragment(fragment: string): boolean {
  return HOST_LINE_FRAGMENT_RE.test(fragment)
}

/**
 * The FIRST line a host line fragment names (`L24` → 24, `L24-L30` → 24), or
 * undefined when the fragment is a heading anchor.
 *
 * The host hands the same number over as `MarkdownDelegate.openFile`'s
 * `options.line`, so this is the fallback for a caller that only has the
 * destination (and the single place that knows the grammar — the editor has
 * one caret, so a range contributes its start).
 */
export function lineOfHostFragment(fragment: string): number | undefined {
  if (!isHostLineFragment(fragment)) return undefined
  const line = Number.parseInt(fragment.slice(1).split('-', 1)[0] ?? '', 10)
  return Number.isSafeInteger(line) && line > 0 ? line : undefined
}

/** Percent-decode one URL piece, tolerating a malformed escape (a literal `%`). */
function decodePercent(value: string): string {
  try {
    return decodeURIComponent(value)
  } catch {
    return value
  }
}

/** The directory part of a path, trailing separator included (`''` when none). */
function directoryOf(path: string): string {
  const at = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'))
  return at === -1 ? '' : path.slice(0, at + 1)
}

/** Join a directory and a relative path with `/` (normalized by the caller). */
function joinPath(directory: string, relative: string): string {
  if (directory === '') return relative
  return `${directory.replace(/[\\/]+$/, '')}/${relative}`
}

/** One destination's fragment separator: its offset and its length. */
interface FragmentSeparator {
  at: number
  length: number
}

/**
 * Find a destination's fragment separator — a literal `#` (as authored, or as
 * the host hands a decoded destination back to `openFile`) or the encoded
 * `%23` this module writes into the source. Returns null when there is none.
 */
function separatorOf(destination: string): FragmentSeparator | null {
  const literal = destination.indexOf('#')
  const encoded = destination.indexOf(ENCODED_HASH)
  if (literal === -1 && encoded === -1) return null
  if (literal === -1) return { at: encoded, length: ENCODED_HASH.length }
  if (encoded === -1 || literal < encoded) return { at: literal, length: 1 }
  return { at: encoded, length: ENCODED_HASH.length }
}

/**
 * The characters GitHub's heading slug DROPS beyond punctuation and symbols:
 * pictographs (every emoji), the variation selectors that follow a good many of
 * them (`🖼️` is U+1F5BC + U+FE0F — GitHub's own pipeline renders an emoji as an
 * `<img>`, so neither character reaches the slug text), regional-indicator pairs
 * (flag emoji, which are `\p{So}` but outside `Extended_Pictographic`), and the
 * control/format/unassigned characters. Combining marks are deliberately NOT
 * here — `\p{M}` survives, as it does on GitHub.
 */
// eslint-disable-next-line no-misleading-character-class -- the ranges are deliberate, not a mis-ordered surrogate pair
const DROPPED_EXTRA_RE = /[\p{Extended_Pictographic}\u{1F000}-\u{1FAFF}\u{FE00}-\u{FE0F}\u{1F1E6}-\u{1F1FF}\p{C}]/gu

/**
 * The GitHub heading slug of one heading's text — the id GitHub itself would
 * give that heading, so the anchors a README's table of contents carries
 * resolve. GitHub's slugger (`github-slugger`) lower-cases ASCII, drops
 * punctuation and symbols, and turns EACH space into its own `-`; it does not
 * trim and does not collapse runs, which is why `## 🛠️ Development & Build`
 * has the id `-development--build` (the leading dash is the space the emoji
 * left behind, the double dash is the removed `&`). Letters, digits and
 * combining marks of ANY script survive, so a Chinese heading keeps its own
 * text as its id.
 *
 * The one deliberate difference from `github-slugger` is where the emoji are
 * removed: GitHub strips them while rendering the heading (to `<img>`), before
 * the slugger ever sees the text, so a slugger run on plain text would keep
 * `🚀` and produce `🚀-install` instead of GitHub's real `-install`. This function
 * drops them here, in the same pass, which yields GitHub's actual ids.
 * @param text - the heading's rendered text.
 * @returns the slug (`''` for a heading with no letters or digits at all).
 */
export function githubHeadingSlug(text: string): string {
  return text
    .toLowerCase()
    .replace(DROPPED_EXTRA_RE, '')
    .replace(/[^\p{L}\p{N}\p{M} _-]/gu, '')
    .replace(/ /g, '-')
}

/**
 * Give every heading under `root` a slug `id`, in document order, `-1`/`-2`
 * suffixed on repeats. Authored ids are kept AND reserved first, so a generated
 * slug can never collide with an explicit anchor later in the document; a
 * heading whose text carries no letters or digits is left alone (an empty id
 * resolves nothing). Idempotent: a second pass over the same tree — the
 * mutation re-runs the surface installer depends on — changes nothing.
 * @param root - the surface container (React owns the tree; ids live outside
 *   React's props, so React never removes them).
 */
export function assignHeadingIds(root: ParentNode): void {
  const headings = [...root.querySelectorAll<HTMLElement>('h1, h2, h3, h4, h5, h6')]
  const taken = new Set<string>()
  for (const heading of headings) {
    if (heading.id !== '') taken.add(heading.id)
  }
  for (const heading of headings) {
    if (heading.id !== '') continue
    const base = githubHeadingSlug(heading.textContent ?? '')
    if (base === '') continue
    let id = base
    for (let suffix = 1; taken.has(id); suffix += 1) id = `${base}-${suffix}`
    heading.id = id
    taken.add(id)
  }
}

/**
 * Collapse the explicit anchors GitHub-style READMEs carry (`<a id="x"></a>`):
 * an `<a>` with an id, no child elements and no text is marked `hidden` — out
 * of the way visually, still in the DOM, so `#x` deep links (and the jump
 * helper below) still resolve. Anchors with any content are untouched.
 * @param root - the surface container.
 */
export function hideEmptyAnchors(root: ParentNode): void {
  for (const anchor of root.querySelectorAll<HTMLAnchorElement>('a[id]')) {
    if (anchor.children.length > 0) continue
    if ((anchor.textContent ?? '').trim() !== '') continue
    anchor.hidden = true
  }
}

/** One post-render pass: heading ids plus empty-anchor collapsing. */
export function prepareMarkdownAnchors(root: ParentNode): void {
  assignHeadingIds(root)
  hideEmptyAnchors(root)
}

/**
 * The pure link judge: what a destination inside a plugin markdown surface
 * means, or null to leave it entirely alone.
 *
 * Fed either shape the pipeline produces — a destination as authored (the
 * source rewriter's input) or the decoded destination the host hands
 * `openFile` (where this module's `%23` has already become a `#`).
 * @param destination - the link destination (a raw `href`-style string).
 * @param docPath - the absolute path of the markdown document being rendered;
 *   relative targets resolve against its directory. Absent for prose surfaces.
 * @param cwd - the session workspace root, the base for prose surfaces.
 * @param allLocalFiles - claim source files too, accepting only empty or line fragments.
 * @returns the resolved target, or null for every link the plugin does not own.
 */
export function markdownAnchorTarget(
  destination: string,
  docPath: string | undefined,
  cwd: string | undefined,
  allLocalFiles = false,
): MarkdownAnchorTarget | null {
  const raw = destination.trim()
  if (raw === '') return null
  const separator = separatorOf(raw)
  const pathPart = separator === null ? raw : raw.slice(0, separator.at)
  const fragment = separator === null ? '' : decodePercent(raw.slice(separator.at + separator.length))
  // `#heading` / `#` — the document's own fragment.
  if (pathPart === '') return { kind: 'same-page', fragment }
  // `https://…`, `mailto:…`, `data:…` — never ours (a drive letter is a path).
  if (SCHEME_RE.test(pathPart) && !DRIVE_RE.test(pathPart)) return null
  // `//host/x.md` — a scheme-relative URL, i.e. remote too.
  if (pathPart.startsWith('//')) return null
  // Match the host parser: a raw query is never a local file reference.
  if (pathPart.includes('?')) return null
  const path = decodePercent(pathPart)
  if (!MARKDOWN_EXT_RE.test(path)
    && (!allLocalFiles || (fragment !== '' && !isHostLineFragment(fragment)))) return null
  return { kind: 'file', path: resolveTargetPath(path, docPath, cwd), fragment }
}

/**
 * Resolve a claimed markdown destination against the document that authored it.
 * Absolute paths (POSIX, drive, UNC) are normalized in place; a relative path
 * joins the document's own directory (or the session cwd); with neither base
 * known the relative spelling is handed on untouched for the opener to resolve
 * against the session cwd.
 */
function resolveTargetPath(path: string, docPath: string | undefined, cwd: string | undefined): string {
  if (isAbsolutePath(path)) return normalizeLocalPath(path)
  const directory = docPath !== undefined && docPath !== '' ? directoryOf(docPath) : (cwd ?? '')
  if (directory === '') return path.replace(/^(?:\.\/)+/, '').replace(/\\/g, '/')
  return normalizeLocalPath(joinPath(directory, path))
}

/**
 * Whether a destination's path part is a LOCAL path the host would otherwise
 * turn into a clickable file link (once a surface provides `openFile`). Remote
 * URLs, scheme-relative URLs and anything already carrying a query (which
 * `parseFileLink` refuses on its own) are excluded.
 */
function isLocalDestination(pathPart: string): boolean {
  if (pathPart === '' || pathPart.includes('?')) return false
  if (pathPart.startsWith('//')) return false
  if (SCHEME_RE.test(pathPart) && !DRIVE_RE.test(pathPart)) return false
  return true
}

/**
 * A local path as a MARKDOWN destination. Markdown treats a backslash before
 * ASCII punctuation as an escape, so `C:\ws\_analysis\r.md` parses to
 * `C:\ws_analysis\r.md` — one separator gone, and the file cannot be found
 * (issue #1037). Emitting forward slashes keeps every separator, and Windows
 * accepts both spellings for the real open. A UNC prefix stays untouched:
 * `\\server\share` must not become the scheme-relative `//server/share`.
 */
function markdownPathOf(path: string): string {
  if (path.startsWith('\\\\')) return path
  return path.replace(/\\/g, '/')
}

/**
 * Rewrite ONE destination for the host renderer (see the module comment).
 * Idempotent: an already-rewritten `%23` destination, a line destination and a
 * fragment-less link all come back untouched.
 */
function rewriteDestination(
  destination: string,
  docPath: string | undefined,
  cwd: string | undefined,
  allLocalFiles = false,
): string {
  const separator = separatorOf(destination)
  const pathPart = separator === null ? destination : destination.slice(0, separator.at)
  const fragment = separator === null ? '' : destination.slice(separator.at + separator.length)
  if (markdownAnchorTarget(destination, docPath, cwd, allLocalFiles) === null) {
    // Not ours: a remote link keeps its own anchor; a local one is pinned back
    // to plain text (`parseFileLink` refuses a destination carrying a query),
    // so the surface's delegate never offers an action it would not serve.
    if (!isLocalDestination(pathPart)) return destination
    const rest = separator === null ? '' : destination.slice(separator.at)
    return `${markdownPathOf(pathPart)}?${rest}`
  }
  // Claimed. Nothing to carry without a fragment; `%23` is already ours.
  if (separator === null) return markdownPathOf(pathPart)
  if (separator.length === ENCODED_HASH.length) return destination
  // A line destination belongs to the host's own grammar, but its PATH still
  // needs the slash normalization (#1037).
  if (isHostLineFragment(fragment)) return `${markdownPathOf(pathPart)}${destination.slice(separator.at)}`
  // A `?` inside the fragment must be encoded too: the host refuses a
  // destination that carries a query (it looks for the `?` before decoding),
  // so an unencoded one would turn the link back into plain text.
  return `${markdownPathOf(pathPart)}${ENCODED_HASH}${fragment.replace(/\?/g, '%3F')}`
}

/**
 * Make the host renderer able to SERVE the local links of one markdown text:
 * a claimed `.md`/`.markdown` destination gets its heading fragment carried as
 * `%23`. Other local destinations stay inert unless `allLocalFiles` opts the
 * surface into opening source files as well.
 *
 * Code regions are masked first (see `maskCodeRegions` — fenced blocks opened
 * by ``` ``` ``` OR `~~~`, and inline code spans), so documentation that
 * demonstrates `[x](./a.md#heading)` is not mutated. Image destinations are left
 * to the renderer's local-image vocabulary (`pathImages`), so
 * a reference definition an IMAGE uses is skipped here as well — neutering it
 * would take the image away from that vocabulary. A definition used only by
 * links is still pinned inert like any other unclaimed local destination.
 * @param text - the markdown source about to be rendered.
 * @param docPath - the rendered document's absolute path (relative-link base).
 * @param cwd - the session workspace root, the base for prose surfaces.
 * @returns the markdown with local link destinations rewritten in place.
 */
export function rewriteLocalMarkdownLinks(
  text: string,
  docPath: string | undefined,
  cwd: string | undefined,
  allLocalFiles = false,
): string {
  const { masked, restore } = maskCodeRegions(text)
  /** Reference labels image syntax resolves through, so those definitions are
   *  left for the renderer's `pathImages` vocabulary instead of being pinned
   *  inert. The label grammar image syntax uses: full `![alt][id]`,
   *  collapsed `![][id]` and the shortcut `![alt]` (which resolves to the
   *  label text itself). Code regions are already masked, so an example inside
   *  a fence is never harvested. */
  const imageLabels = new Set<string>()
  {
    const labelRe = /!\[([^\]]*)\](?:\[((?:[^\][]|\[[^\]]*\])*)\])?/g
    let match: RegExpExecArray | null
    while ((match = labelRe.exec(masked)) !== null) {
      const alt = match[1] ?? ''
      const ref = match[2]
      imageLabels.add((ref !== undefined && ref !== '' ? ref : alt).toLowerCase())
    }
  }

  const links = masked
    // Inline links. The negative lookbehind keeps IMAGE destinations out, and
    // the label may hold ONE nested bracket pair — `[![badge](./b.svg)](./x.md)`
    // is a README staple, and matching only up to the inner `]` would read the
    // badge's own destination as the link's. The label is re-emitted verbatim,
    // so nested content keeps whatever the image pass gave it.
    // An angle-delimited destination is matched as a whole: those brackets are
    // markdown syntax, not path characters, and they are the only way a
    // destination may carry a space (or a parenthesis). They are stripped
    // before the judgement and re-emitted around the rewritten inner text.
    .replace(
      /(?<!!)\[((?:[^[\]]|\[[^\]]*\])*)\]\((<[^<>\n]*>|[^)\s]+)((?:\s+"[^"]*")?)\)/g,
      (_match, label: string, destination: string, title: string) => {
        const bracketed = destination.startsWith('<') && destination.endsWith('>')
        const inner = bracketed ? destination.slice(1, -1) : destination
        const rewritten = rewriteDestination(inner, docPath, cwd, allLocalFiles)
        return `[${label}](${bracketed ? `<${rewritten}>` : rewritten}${title})`
      },
    )
    // Reference definitions. An image-referenced definition stays verbatim so
    // the renderer can resolve it through `pathImages`; every other local one
    // is pinned inert like the inline links above (remote URLs untouched).
    .replace(
      /^(\s*\[([^\]]+)\]:\s*)(<[^>]+>|[^\s]+)/gm,
      (match, head: string, label: string, destination: string) => {
        if (imageLabels.has(label.toLowerCase())) return match
        // A `<…>` destination keeps its brackets: they are what lets the path
        // carry a space, and dropping them would truncate the link.
        const bracketed = destination.startsWith('<') && destination.endsWith('>')
        const inner = bracketed ? destination.slice(1, -1) : destination
        const rewritten = rewriteDestination(inner, docPath, cwd, allLocalFiles)
        return `${head}${bracketed ? `<${rewritten}>` : rewritten}`
      },
    )

  return restore(links)
}

/**
 * The element a fragment names, or null. Both the fragment as written and its
 * slug form are tried, so `#Some Heading` and `#some-heading` both land. The
 * scan is a linear walk over `[id]` rather than a selector: ids come from
 * arbitrary markdown text and need no CSS escaping this way.
 * @param root - the surface container.
 * @param fragment - the percent-decoded fragment.
 */
function findAnchorTarget(root: ParentNode, fragment: string): HTMLElement | null {
  const wanted = new Set([fragment, githubHeadingSlug(fragment)])
  wanted.delete('')
  if (wanted.size === 0) return null
  for (const element of root.querySelectorAll<HTMLElement>('[id]')) {
    if (wanted.has(element.id)) return element
  }
  return null
}

/** Whether an element can scroll its own content right now. */
function isScrollable(element: HTMLElement): boolean {
  const overflowY = window.getComputedStyle(element).overflowY
  return (overflowY === 'auto' || overflowY === 'scroll' || overflowY === 'overlay')
    && element.scrollHeight > element.clientHeight
}

/**
 * The scroller a jump writes to: the nearest scrollable ancestor of the surface
 * container — the preview's own scroll box — falling back to the container
 * itself. Never `window.scrollTo` (nor `scrollIntoView`, which walks every
 * scrollable ancestor and would drag the whole sidebar).
 */
function scrollHostFor(container: HTMLElement): HTMLElement {
  for (let node: HTMLElement | null = container; node !== null; node = node.parentElement) {
    if (isScrollable(node)) return node
  }
  return container
}

/**
 * A `hidden` element has no layout box, so measuring it would report the
 * viewport origin: resolve a hidden explicit anchor through its nearest visible
 * ancestor, which is exactly where the id sits in the flow.
 */
function visibleAncestorOf(target: HTMLElement): HTMLElement {
  let node = target
  while (node.hidden && node.parentElement !== null) node = node.parentElement
  return node
}

/**
 * Scroll one element to the top of the surface's own scroller (the measured box
 * of `container`, so nothing outside it moves).
 * @param container - the surface container.
 * @param target - the element to reveal.
 */
function scrollAnchorIntoView(container: HTMLElement, target: HTMLElement): void {
  const scroller = scrollHostFor(container)
  const box = visibleAncestorOf(target)
  const offset = box.getBoundingClientRect().top - scroller.getBoundingClientRect().top + scroller.scrollTop
  scroller.scrollTop = Math.max(0, offset - SCROLL_TOP_PADDING)
}

/**
 * Land `fragment` inside `container`: open a collapsed `<details>` ancestor
 * (the same courtesy the preview's own outline pays) and scroll the surface's
 * own scroller. A missing target is a silent no-op — a stale link must neither
 * throw nor move the reader.
 * @returns whether the document actually carries the fragment.
 */
export function jumpToFragment(container: HTMLElement, fragment: string): boolean {
  // A bare `#` link means "back to the top" (READMEs use it as such).
  if (fragment === '') {
    scrollHostFor(container).scrollTop = 0
    return true
  }
  const target = findAnchorTarget(container, fragment)
  if (target === null) return false
  target.closest('details:not([open])')?.setAttribute('open', '')
  scrollAnchorIntoView(container, target)
  return true
}

/** The pending cross-file fragments, keyed by session + absolute target path. */
const pendingAnchors = new Map<string, { fragment: string; at: number }>()

/** The lookup key of one document: session + its path, separator- and
 *  traversal-normalized so the two spellings a surface and the editor hold
 *  (`/p/a.md` vs `\p\a.md`, cwd-relative vs absolute) meet. */
function anchorKey(sessionId: string, cwd: string | undefined, path: string): string {
  const absolute = isAbsolutePath(path) ? path : joinPath(cwd ?? '', path)
  return `${sessionId}::${normalizeLocalPath(absolute).replace(/\\/g, '/')}`
}

/**
 * Drop every parked fragment whose TTL ran out.
 *
 * The TTL is already honoured when a fragment is TAKEN, but a fragment parked
 * for a document the reader never opens is never taken — it would sit in the
 * map for the page's lifetime (since v0.25 every visited native tab body stays
 * mounted, and every cross-file link click parks one entry). Sweeping on WRITE
 * is what bounds it: a write is the only event that can add an entry.
 *
 * @returns how many expired entries were dropped.
 */
export function sweepPendingAnchors(): number {
  const now = Date.now()
  let dropped = 0
  for (const [key, entry] of pendingAnchors) {
    if (now - entry.at <= PENDING_TTL_MS) continue
    pendingAnchors.delete(key)
    dropped += 1
  }
  return dropped
}

/**
 * Park the fragment a cross-file link wants to land on, for the target
 * document's own surface to take once it mounts.
 * @param sessionId - the session both documents live in.
 * @param cwd - that session's workspace root (path resolution).
 * @param path - the target file (absolute, or cwd-relative).
 * @param fragment - the decoded fragment (`''` parks nothing).
 */
export function rememberMarkdownAnchor(
  sessionId: string,
  cwd: string | undefined,
  path: string,
  fragment: string,
): void {
  if (fragment === '') return
  sweepPendingAnchors()
  pendingAnchors.set(anchorKey(sessionId, cwd, path), { fragment, at: Date.now() })
}

/**
 * Take (and clear) the fragment parked for one document. The entry is always
 * consumed — a surface that takes it and finds no such heading does not leave
 * it behind for a later, unrelated open.
 * @returns the fragment, or null when nothing (fresh) is parked.
 */
export function takeMarkdownAnchor(sessionId: string, cwd: string | undefined, path: string): string | null {
  const key = anchorKey(sessionId, cwd, path)
  const entry = pendingAnchors.get(key)
  if (entry === undefined) return null
  pendingAnchors.delete(key)
  return Date.now() - entry.at > PENDING_TTL_MS ? null : entry.fragment
}
