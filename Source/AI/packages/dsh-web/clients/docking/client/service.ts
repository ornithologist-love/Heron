/**
 * The BetterSidebar client service: a registry that external plugins use
 * to contribute sidebar tab types, file previewers, and workspace presets.
 * Consumers inject `ctx.betterSidebar` and register through `ctx.effect`,
 * which runs the returned disposer when the plugin unloads.
 *
 * Design notes:
 * - The registry is synchronous-snapshot (Map + listener set) so React
 *   can read it through `useSyncExternalStore` without tearing.
 * - `dedupeKey` unifies the three open-tab strategies the builtins used to
 *   hardcode: single-instance (`() => type`), per-path (`tab => tab.path`),
 *   and per-id (`tab => tab.id` for diff tabs whose id is change-derived).
 *   `single: true` is sugar for `dedupeKey: () => id`.
 * - `createTab` lets a descriptor own tab instantiation (the side chat
 *   builtin uses it to mint one `sidechat:<threadId>` tab per thread).
 * - `matchFileViewer` walks descriptors in priority order (desc, stable):
 *   per descriptor it tries `detect` first (when `head` bytes are given),
 *   then `exts`; `exts: []` is a catch-all that matches any path.
 */
import type { ReactNode } from 'react'
import type { Context, ExternalWorkspacePreset } from '../context-types.ts'
import {
  activateTab as activateTabReducer, allStateLeaves, closeTab as closeTabReducer,
  mintTabId, activeSide, containerOfPane, openContentInCenter, openDockTab, openTabBeside, openTabInFloat, openTabInPanel, patchTab, type DockTabPlacement,
  stateLeafWithTab, tabOpenIn, updatePanel,
  BOTTOM_ONLY_SIDE, DEFAULT_PANEL_SIDE, RETIRED_PANEL_SIDES, SIDE_OPEN_SIDE,
  type DockSide, type SidebarSnapshot, type SidebarState, type SidebarStore, type SidebarTab, type TabType,
} from './state.ts'
import { baseName, extOf } from './paths.ts'
import { hostRouteUrl as resolveHostRoute } from './host-route-url.ts'
import { builtinFileIcon, builtinFolderIcon } from './file-icons.tsx'
import type { SessionScope } from './api.ts'
import type { SidebarPrefs } from '../prefs-shared.ts'
import type { EditLimitReason } from '../editor-limits.ts'
import { armLineEnd } from './line-target.ts'

/**
 * Public state vocabulary re-exported for consumers (type-only; the values
 * stay internal). External plugins name these types in their descriptors —
 * e.g. `dedupeKey: (tab: SidebarTab) => tab.id`, `createTab: (state: SidebarState) => …`,
 * or `badge: (…, state: SidebarState) => …`.
 */
export type {
  SidebarTab,
  SidebarState,
  SidebarStore,
  SidebarSnapshot,
  SidebarDiffRef,
  TabType,
} from './state.ts'
export type { SessionScope } from './api.ts'
export type { SidebarPrefs } from '../prefs-shared.ts'
export type { ExternalWorkspacePreset } from '../context-types.ts'

/** The row control a declarative setting renders as in the settings popup. */
export type SidebarSettingToggleType = 'switch' | 'text' | 'number' | 'select' | 'patterns'

/** One option of a `type: 'select'` setting row. */
export interface SidebarSettingSelectOption {
  /** The value written to the setting key when this option is picked
   *  (JSON-serializable: string / number / boolean). */
  value: string | number | boolean
  /** Option title (i18n friendly: string or () => string). */
  title: string | (() => string)
  /** Option description (i18n friendly); rendered under the title in the
   *  icon dropdown. */
  desc?: string | (() => string)
  /** Option icon: when ANY option declares one, the dropdown renders
   *  big-icon option cards and the closed control shows the selected
   *  option's icon too; without icons both are a single line of text. */
  icon?: ReactNode | ((size: number) => ReactNode)
}

/** One declarative setting of a tab/viewer, rendered as a nested row in the
 *  Side card settings page (e.g. the Subagent page's "auto-open when a
 *  subagent appears" switch, or the terminal's custom font rows). `type`
 *  selects the control: 'switch' (default) renders the custom switch,
 *  'text' a free-form input committed on blur/Enter, 'number' a numeric
 *  input clamped to `min`/`max`, 'select' a dropdown over the declared
 *  `options` (single-pick writes the option's value; `multi: true` writes
 *  the array of picked values and defaults to false), 'patterns' an
 *  editable string list (chips with a remove button + an add input) that
 *  commits the whole `string[]` value — the setting key must hold a string
 *  array (the editor's `explorerExclude` glob list uses it). */
export interface SidebarSettingToggle {
  /** The SidebarPrefs field this toggle reads and writes ('autoOpenSubagent'). */
  key: string
  /** Row title (i18n friendly: string or () => string). */
  title: string | (() => string)
  /** Row description (i18n friendly). */
  desc?: string | (() => string)
  /** Row control type; defaults to 'switch' (backward compatible). */
  type?: SidebarSettingToggleType
  /** Lower bound for `type: 'number'` rows (clamped on commit). */
  min?: number
  /** Upper bound for `type: 'number'` rows (clamped on commit). */
  max?: number
  /** Input placeholder for `type: 'text'` rows. */
  placeholder?: string
  /** Input placeholder for the add input of `type: 'patterns'` rows. */
  patternsPlaceholder?: string
  /** Unit suffix rendered after the input (e.g. 'px' for a size row). */
  unit?: string
  /** Options of a `type: 'select'` row. */
  options?: readonly SidebarSettingSelectOption[]
  /** Whether a `type: 'select'` row allows picking several options (the
   *  stored value is then an array of option values); defaults to false. */
  multi?: boolean
  /**
   * The value the row SHOWS (and the feature acts on) before the user ever
   * wrote it (v0.12.0+ `pluginToggles` rows). Those rows read their value from
   * the descriptor's own `pluginSettings[id]` blob, which is EMPTY on a fresh
   * document — and unlike a host pref, a plugin value has no schema default to
   * lean on, so a select row would render its "no value" placeholder while the
   * feature already behaves as its default. Declaring the initial value here
   * keeps the row honest without the user having to re-pick it.
   *
   * Ignored by `toggles` rows: their host pref already resolves the schema
   * default, and the settings seam drops keys that are not PrefsSchema fields.
   */
  defaultValue?: unknown
}

/** Props of a descriptor's custom settings panel (`settings.render`). */
export interface SidebarSettingsRenderProps {
  store: SidebarStore
  service: BetterSidebarService
  prefs: SidebarPrefs
  /** This descriptor's own persisted settings blob (from `pluginSettings[id]`). */
  pluginSettings: Record<string, unknown>
  /** Persist one plugin-owned setting of this descriptor. */
  updatePluginSetting(key: string, value: unknown): void
  /** Close the settings popup. */
  close(): void
}

/** Declarative settings of one registered tab or file viewer. */
export interface SidebarSettingsDeclaration {
  /**
   * Extra settings rows rendered under the feature's own row in the
   * settings page (only while the feature is enabled). Keys must be fields
   * of the host's PrefsSchema (built-ins: 'autoOpenSubagent',
   * 'agentTerminalTools', 'agentOpenTools', 'terminalFontFamily'); unknown
   * keys are dropped by the settings seam.
   */
  toggles?: readonly SidebarSettingToggle[]
  /**
   * Plugin-owned settings rows (v0.12.0+): same row controls as `toggles`
   * (switch/text/number), but the keys are plugin-local and persisted in
   * the sidebar's own prefs document under `pluginSettings[<descriptor id>]`
   * — no host PrefsSchema field needed. Values must be JSON-serializable
   * (the row controls produce strings / numbers / booleans).
   */
  pluginToggles?: readonly SidebarSettingToggle[]
  /**
   * Custom settings panel (v0.12.0+): when given, the gear popup renders
   * this instead of the row lists (`toggles` / `pluginToggles`). Receives
   * the shared store/service, the live prefs, the descriptor's own
   * `pluginSettings` blob, and a persistence helper.
   */
  render?: (props: SidebarSettingsRenderProps) => ReactNode
}

/** Stable resource owner exposed to every workspace plugin page. */
export interface WorkspaceTabScope {
  readonly key: string
  readonly path?: string
}

/** Props every tab component receives (builtins and external alike). */
export interface TabComponentProps {
  ctx: Context
  store: SidebarStore
  scope: SessionScope
  /** Stable across conversation changes; resource effects key on workspace, actions use scope. */
  workspace?: WorkspaceTabScope
  tab: SidebarTab
  /** Whether this tab is the active one AND the panel is open (live views pause otherwise). */
  visible: boolean
  /** The explorer's expanded directory set (ExplorerView). */
  expanded?: string[]
  /** The explorer's reveal-highlight set (ExplorerView; "Show in folder" targets). */
  revealed?: string[]
  onToggleDir?: (path: string) => void
  onReferenceFile?: (path: string, isDir: boolean) => void
  onOpenFile?: (path: string) => void
  onOpenDiff?: (tab: SidebarTab) => void
  onSubagentJump?: (childSessionId: string) => void
}

/** Describes one kind of sidebar tab (builtins register themselves too). */
export interface TabDescriptor {
  /** Unique id; also the `SidebarTab.type` value (`'explorer'`, `'my-plugin:db'`). */
  id: string
  title: string | (() => string)
  /**
   * One-line description of what this tab shows, rendered under the title in
   * the host's new-tab list (DSH's native right Sidebar guide page). DSH
   * 0.1.5-rc.1+ renders descriptions only while the guide lists at most 4
   * entries — a longer list drops every description and shows titles alone —
   * and a descriptor that declares none renders the title by itself (the
   * host no longer substitutes a generic fallback, so declare the real
   * purpose of the page). Evaluated at render time, so a function follows
   * the active locale.
   */
  description?: string | (() => string)
  icon?: ReactNode | ((size: number) => ReactNode)
  /** + menu sort order (ascending); default 100. */
  order?: number
  /** Hide from the + menu (the editor tab is opened by file-open, not by the menu). */
  hidden?: boolean
  /**
   * Bottom-workbench-only type (v0.26.0+): offered in the plugin's OWN bottom
   * + menu and nowhere else. Without this flag every registered type also
   * becomes a tab type of DSH's native right Sidebar — a guide capsule plus a
   * `kind` the host can open — which is wrong for a page that only makes sense
   * docked under the conversation. (`terminal-bottom` is the case: its host
   * counterpart is DSH's own right-Sidebar `terminal` type, so a second
   * capsule titled "Terminal" is exactly the shadowing
   * `tests/e2e/mount.e2e.ts` pins as absent.)
   *
   * Effects: `openTab` forces this type's landing to the bottom workbench
   * whatever `target` the caller asked for, and the native surface registers
   * neither a type nor a guide entry for it. `hidden` is unrelated — that one
   * hides a type from the + menu while keeping its native tab.
   */
  bottomOnly?: boolean
  /** Content uses the same center canvas and docking lifecycle as files; tools use the inspector. */
  surface?: 'tool' | 'content' | ((tab: SidebarTab) => 'tool' | 'content')
  /** Resource ownership; defaults to workspace. Session pages never enter shared layouts. */
  lifetime?: 'workspace' | 'session'
  /**
   * + menu disabled predicate (e.g. terminal at capacity). Receives the
   * session scope and the live sidebar state (counts, expansions).
   */
  available?: (ctx: Context, scope: SessionScope, state: SidebarState) => boolean
  /**
   * Single-instance sugar: `true` is shorthand for `dedupeKey: () => id`
   * (opening the tab focuses an existing one of the same type instead of
   * creating a duplicate). `single: true` takes precedence over a resource key;
   * a type without a resource key or `multiple: true` is single by default. Builtins: explorer/git/subagent use `single: true`.
   */
  single?: boolean
  /**
   * Opt into independent page occurrences (e.g. one side-chat tab per
   * thread). Without a factory, each open receives a new id from the registry.
   * A predicate is re-evaluated on every open and native sync, so a settings
   * flip re-registers the native type without a restart.
   */
  multiple?: boolean | (() => boolean)
  /**
   * If provided, opening a tab whose `dedupeKey(tab)` matches an existing
   * tab's key focuses the existing one instead of creating a new one.
   * Returning `undefined` means "no dedup — always open a new tab".
   * Builtins: editor uses `tab => tab.path`; diff uses `tab => tab.id`
   * (openDiffTab mints change-derived ids).
   */
  dedupeKey?: (tab: SidebarTab) => string | undefined
  /**
   * Custom tab creation (minting the `SidebarTab` and any state patches).
   * Return `null` to refuse creation. The side chat builtin uses this to mint
   * one tab per thread and to park a pending thread id in `meta`.
   * When omitted, a default `{ id, type, title }` tab is created.
   */
  createTab?: (state: SidebarState, seed?: OpenTabSeed) => { tab: SidebarTab; patch?: Partial<SidebarState> } | null
  /** Accept explicitly requested URL opens without intercepting ordinary link clicks. */
  explicitUrl?: boolean
  /**
   * External-link target claim (v0.13.0+): when a GUI external-link click
   * is taken over, the first registered tab whose `urlTarget(url)` returns
   * true is opened with `openTab({ type, url, title: hostname })` — the URL
   * is the whole payload (the tab reads it from `tab.path`). Registration
   * order wins (first claim first served); a disabled tab type is skipped;
   * a throwing predicate is swallowed (console.error, the type is skipped).
   * A click no type claims is NOT taken over at all: it stays with whoever
   * rendered the link (DSH 0.1.7's own chat view routes http(s) by the
   * user's link-opening preference and falls back to a real browser tab).
   * To host more than one URL at a time, mint per-URL ids through `createTab` (the
   * browser builtin's pattern); otherwise the id safety net focuses the
   * existing tab of the same type and the new URL is not applied.
   */
  urlTarget?: (url: URL) => boolean
  /**
   * Declarative settings shown in the Side card settings page: every
   * registered tab gets an enable/disable switch (icon + title + id), and
   * `settings.toggles` adds nested switches tied to SidebarPrefs fields
   * (e.g. the subagent tab's 'autoOpenSubagent').
   */
  settings?: SidebarSettingsDeclaration
  /**
   * Tab-strip badge (v0.12.0+): a small pill rendered on the tab next to
   * the icon — a number renders as a count (99+ capped), a string renders
   * as-is, null/undefined hides the badge. Called on every tab-bar render,
   * so keep it cheap; a throw is swallowed (no badge shown).
   */
  badge?: (ctx: Context, scope: SessionScope, state: SidebarState) => string | number | null | undefined
  /**
   * Right-aligned action area for the tab strip (v0.25.0+). When the tab is
   * active, the returned ReactNode renders at the right end of its pane's
   * tab strip (between the + button and the panel's close control). Lets a
   * descriptor put its toolbar directly in the strip instead of a separate
   * header row below it. Returning null/undefined renders nothing at all
   * (not even an empty wrapper); a throw is swallowed (no actions shown).
   * Called on every tab-strip render, so keep it cheap.
   *
   * `tab` is the open instance this strip is rendering for: with
   * `single: false` and split panes, several instances of one type can be
   * open at once and every pane renders its own strip, so toolbar actions
   * (restart / close / …) must target `tab`, never "the" tab of this type.
   * `paneId` is that strip's pane (compare with `state.activePane` to tell
   * whether the pane is the focused one).
   */
  rightActions?: (ctx: Context, scope: SessionScope, state: SidebarState, tab: SidebarTab, paneId: string) => ReactNode
  /**
   * Lifecycle callbacks (v0.12.0+). Fired by the SERVICE paths only:
   * `onOpen` when an open actually creates a tab (a dedupe/id-safety-net
   * focus is NOT an open — it fires `onActivate` instead), `onActivate`
   * when a tab is focused (dedupe focus, id-safety-net focus, or the
   * tab-bar activation), `onClose` when a tab is closed through
   * `closeTab`. Builtin-only flows that mutate state directly (the diff
   * split placement, agent-terminal reconcile) never touch external tabs
   * and fire no callbacks. A throwing callback is logged and never breaks
   * the open/close/activate flow.
   */
  onOpen?: (tab: SidebarTab, scope: SessionScope) => void
  onActivate?: (tab: SidebarTab, scope: SessionScope) => void
  onClose?: (tab: SidebarTab, scope: SessionScope) => void
  component: (props: TabComponentProps) => ReactNode
}

/** How the host loads a file's bytes for one viewer. */
export type FileFetchStrategy =
  | 'none'               // no bytes needed (image/pdf/office fetch through mediaUrl themselves)
  | 'fsRead'             // text read through /sidebar/api fs.read
  | 'mediaUrl'           // the viewer gets a media URL string
  | 'custom'             // the viewer's load() fetches its own bytes
  | 'binary-download'    // show the unsupported-file notice

/** Props every file viewer component receives. */
export interface FileViewerProps {
  ctx: Context
  store: SidebarStore
  scope: SessionScope
  path: string
  title: string
  /** The matching descriptor's id (`'code'`, `'my-plugin:csv'`). */
  viewerId: string
  /** The 1-based line the tab's file reference named, when it carried one
   *  (`a/b.c#L131`, `a/b.c:131` — see #826). A viewer that renders text
   *  positions the reader there once, on arrival; every other viewer ignores
   *  it. Absent on an ordinary open. */
  line?: number
  /** The last 1-based line of the landing RANGE, with {@link
   *  FileViewerProps.line} — a quote chip's click-through carries the quoted
   *  span, and the text viewer flashes `line..lineEnd` so the span is visible
   *  at a glance rather than a caret somewhere. It rides the plugin's own
   *  side channel (`line-target.ts`), not the host's resource parameters,
   *  which declare `line` only. Absent = a single-line landing. */
  lineEnd?: number
  /** The viewer reports that it has APPLIED the `line` it was handed (or that
   *  the line does not apply to it), and the host stops handing it out: the
   *  line is one navigation, not a mode of the file. The host has to own that
   *  memory — a reload remounts the viewer, so a viewer that only remembers
   *  the line inside itself would receive it again after every refresh and
   *  switch Markdown back to source mode. Optional: absent means "keep handing it out". */
  onLineConsumed?: () => void
  /** fsRead text content (fetchStrategy='fsRead'). Absent when the file is
   *  above the editable threshold — see {@link largeFile}. */
  content?: string
  /** The file's size in bytes, as the host measured it for this read. */
  size?: number
  /**
   * Present when the host refused to hand the document over because the file
   * is above the editable threshold, or because one of its lines is too long
   * for CodeMirror's per-line virtualization (#1165). The viewer renders a
   * read-only paged preview instead of an editor: CodeMirror has to hold the
   * whole document in the browser, which is exactly what a file this size —
   * or this line — makes impossible. `reason` carries which limit was hit.
   */
  largeFile?: { size: number; reason?: EditLimitReason }
  /** Last-modified time (ms) of the loaded bytes — the built-in text editor's
   *  save baseline (a file that changed on disk since refuses the write).
   *  Absent for viewers/loads that carry no baseline. */
  mtimeMs?: number
  /** mediaUrl for the path (fetchStrategy='mediaUrl'). */
  mediaUrl?: string
  /** custom load() return value (fetchStrategy='custom'). */
  customData?: unknown
  /** Internal (built-in text editor): 'host' asks the viewer to skip its own
   *  toolbar row — the editor host's merged-mode header renders it instead,
   *  fed through the two callbacks below. Viewers that ignore these fields
   *  render exactly as before. */
  toolbar?: 'self' | 'host'
  /** Internal: whether this tab is the ACTIVE one with its panel open. Native
   *  tabs stay mounted while parked, so an over-limit preview must know to
   *  stop reading pages for a tab nobody is looking at. Absent = visible. */
  visible?: boolean
  /** Internal: the viewer reports its toolbar state (mode/dirty/save). */
  onToolbarState?: (state: EditorToolbarState) => void
  /** Internal: the viewer registers its toolbar commands on mount (null on
   *  unmount). */
  onToolbarControls?: (controls: EditorToolbarControls | null) => void
  /** Internal: reload the file from disk (the save-conflict banner's action). */
  onReload?: () => void
  /** An independent presentation installed by the registered text viewer. */
  textEditor?: import('./file-editor-presentation.ts').FileEditorPresentation
}

/** The toolbar state a text editor reports to the host's merged-mode header. */
export interface EditorToolbarState {
  /** Whether the viewer exposes rendered and source modes. */
  modes: boolean
  mode: 'preview' | 'edit'
  /** Rendered and source modes share one editable buffer. */
  editorModeLabels?: { preview: string; edit: string }
  dirty: boolean
  /** Whether saving applies (an editable document was loaded). */
  editable: boolean
  /** Whether the viewer is showing the read-only paged preview for an
   *  over-limit file. Nothing can be edited or saved in that state, so the
   *  header drops the save button and the viewer's own notice carries the
   *  size and the download escape hatch. */
  largeFile?: boolean
  saveState: 'idle' | 'saving' | 'saved' | 'failed'
}

/** The commands the host's merged-mode header sends back to the viewer. */
export interface EditorToolbarControls {
  setMode(mode: 'preview' | 'edit'): void
  save(): void
  /**
   * Open the viewer's find panel (the header's magnifier). OPTIONAL: a viewer
   * with no find surface omits it. The shared CodeMirror surface provides
   * search for both rendered Markdown and ordinary text.
   */
  search?(): void
}

/** Describes one file previewer (builtins register themselves too). */
export type FileViewerDescriptor = {
  /** Unique id (`'image'`, `'pdf'`, `'my-plugin:csv'`). */
  id: string
  /** Display name for the settings inventory (falls back to `id` when absent). */
  title?: string | (() => string)
  /** Icon shown in the settings inventory. */
  icon?: ReactNode | ((size: number) => ReactNode)
  /** Lowercase extensions without leading dot (`['png','jpg']`). `[]` = match any (catch-all). */
  exts: readonly string[]
  /** Higher wins; default 0. Builtins use 0; the catch-all `code` viewer uses -100. */
  priority?: number
  fetchStrategy: FileFetchStrategy
  /**
   * Content sniff: when `head` bytes are available the descriptor's `detect`
   * is consulted before its `exts` (per-descriptor, in priority order).
   */
  detect?: (path: string, head: Uint8Array) => boolean
  /** fetchStrategy='custom' loader. `signal` (v0.12.0+) aborts on viewer
   *  teardown / re-match; loaders that ignore it keep working. */
  load?: (path: string, scope: SessionScope, signal?: AbortSignal) => Promise<unknown>
  /**
   * Declarative settings shown in the Side card settings page: every
   * registered viewer gets an enable/disable switch (icon + title + exts).
   */
  settings?: SidebarSettingsDeclaration
} & ({ component: (props: FileViewerProps) => ReactNode; textEditor?: never }
  | { component?: never; textEditor: NonNullable<FileViewerProps['textEditor']> })

/**
 * Describes one external file-icon registration (feature `fileIcons`).
 * Registrations override the built-in per-extension glyph map for their
 * extensions; unlike the built-ins (monochrome `currentColor` per the skin
 * contract), a registration's icon may be ANY ReactNode — colored included —
 * and the registering plugin owns how its colors behave across skins.
 */
export interface FileIconDescriptor {
  /** Unique id (`'my-plugin:icons'`). */
  id: string
  /**
   * Lowercase extensions without leading dot (`['csv','tsv']`). `[]` = the
   * global default (catch-all): it only claims files the built-in glyph map
   * does not cover — registered specifics and built-in glyphs always outrank
   * it. OMITTED = no extension rule at all (a `names`-only registration is
   * NOT a catch-all). Two values are RESERVED for directory rows (never
   * matched against real file extensions): `'folder'` (a closed directory)
   * and `'folder-open'` (an expanded directory) — see `FOLDER_EXT`.
   */
  exts?: readonly string[]
  /**
   * Exact FILE names (basename, case-insensitive — `['package.json',
   * 'Dockerfile']`), the `fileNames` half of an icon theme. Name matches
   * outrank extension matches, so a theme can color `package.json` apart
   * from every other `.json`. Omitted/`[]` = no name rule.
   */
  names?: readonly string[]
  /**
   * Exact DIRECTORY names (basename, case-insensitive — `['node_modules',
   * 'src']`), the `folderNames` half of an icon theme. A name match outranks
   * the reserved `'folder'`/`'folder-open'` exts, and a descriptor with
   * `folderNames` only claims the directories it names (never every folder —
   * that is what the reserved exts are for). Omitted/`[]` = no name rule.
   */
  folderNames?: readonly string[]
  /** Higher wins; default 0. Registered icons always outrank the built-in map. */
  priority?: number
  /**
   * Size-aware icon factory (the tree and file tabs render at 14 today).
   * `open` is the directory's expanded state for a DIRECTORY row and
   * `undefined` for a file row — a folder icon uses it to pick between the
   * closed and opened glyph.
   */
  icon: (path: string, size: number, open?: boolean) => ReactNode
}

/** The row a file action is asked about — everything `when` sees. */
export interface FileActionRow {
  /** ABSOLUTE path of the row the action was invoked on. */
  path: string
  /** The tree's workspace root (absolute), when the tree knows one. */
  root: string | undefined
  /** The host session whose conversation owns this tree. */
  sessionId?: string
  /** Whether the target is a directory row. */
  isDir: boolean
}

/** What a tab action is handed when it runs. */
export interface TabActionContext {
  /** The tab whose header drew the button. */
  tabId: string
  /** The tab's type (`editor`, `terminal`, …). */
  tabType: string
  /** The session the tab belongs to. */
  sessionId: string
  /** The tab's file path; `''` for a path-less tab (the Files home). */
  path: string
  /** Whether the tab shows a directory instead of a file. */
  isDir: boolean
  /** The tab's current title. */
  title: string
  /**
   * Show a message in the sidebar's own error strip. Use it for anything the
   * user must read; an exception thrown by `run` reaches the same strip as
   * `error.message`.
   */
  fail: (message: string) => void
}

/**
 * Describes one external tab action (feature `tabActions`): a button in the
 * editor's header, right of the built-in save / reload / tree controls.
 *
 * The callback runs CLIENT-SIDE only — the plugin that registers it owns the
 * work (its own routes, its own toasts). The header contributes the entry
 * point and the error strip; it never uploads, copies or moves anything.
 */
export interface TabActionDescriptor {
  /** Unique id (`'my-plugin:upload'`). Re-registering the same id throws. */
  id: string
  /** Button label (i18n-friendly: string or a thunk). Empty = glyph only. */
  label: string | (() => string)
  /** Tooltip / accessible name; defaults to the label. */
  title?: string | (() => string)
  /** Leading glyph for the button. */
  icon?: ReactNode | ((size: number) => ReactNode)
  /** Order among external actions; ascending, default 0. */
  order?: number
  /**
   * Whether the action applies to one tab. Called once per header render, so
   * it must be cheap and side-effect free. Omitted = every editor tab.
   */
  when?: (context: Omit<TabActionContext, 'fail'>) => boolean
  /**
   * Do the work. A rejected promise is reported as `error.message` in the
   * sidebar's error strip; a resolved one says nothing (the owner reports its
   * own outcome). Runs are guarded per (id, tabId): a second press while the
   * first is in flight is ignored.
   */
  run: (context: TabActionContext) => void | Promise<void>
}

/** What a file action is handed when it runs. */
export interface FileActionContext extends FileActionRow {
  /**
   * Show a message in the file tree's own error strip (the same strip a failed
   * rename or open-in-app lands in). Use it for anything the user must read;
   * an exception thrown by `run` reaches the same strip as `error.message`.
   */
  fail: (message: string) => void
}

/**
 * Describes one external file action (feature `fileActions`): a row-menu item,
 * and optionally a hover button on the row itself.
 *
 * The callback runs CLIENT-SIDE only — the plugin that registers it owns the
 * work (its own routes, its own toasts). The tree contributes the entry point
 * and the failure strip; it never uploads, copies or moves anything itself.
 */
export interface FileActionDescriptor {
  /** Unique id (`'my-plugin:upload'`). Re-registering the same id throws. */
  id: string
  /** Menu and hover label (i18n-friendly: string or a thunk). */
  label: string | (() => string)
  /** Leading glyph for the menu row and the hover button. */
  icon?: ReactNode | ((size: number) => ReactNode)
  /** Order among external actions; ascending, default 0 (built-ins are unaffected). */
  order?: number
  /**
   * Render a hover button on the row as well as the menu item (default
   * false: menu only). The button shows the same label through `title` /
   * `aria-label`, so a glyph-only affordance stays readable.
   */
  row?: boolean
  /**
   * Claim DIRECTORY rows too (default false). The action gets `isDir` in its
   * context either way, so it can refine the decision itself.
   */
  dirs?: boolean
  /**
   * Whether the action applies to one row. Called per row render (for `row`)
   * and once per menu open, so it must be cheap and side-effect free. Omitted
   * = every row this descriptor's `dirs` setting allows.
   */
  when?: (row: FileActionRow) => boolean
  /**
   * Do the work. A rejected promise is reported as `error.message` in the
   * tree's error strip; a resolved one says nothing (the owner reports its
   * own outcome). Runs are guarded per (id, path): a second press while the
   * first is in flight is ignored.
   */
  run: (context: FileActionContext) => void | Promise<void>
}

/**
 * Reserved `exts` values that claim DIRECTORY rows instead of file
 * extensions: `'folder'` matches a closed directory, `'folder-open'` an
 * expanded one (`folderIcon(path, open)` resolves them). They are filtered out of
 * real-extension matching, so a file literally named `x.folder` is NOT
 * claimed by a folder registration.
 */
export const FOLDER_EXT = 'folder' as const
export const FOLDER_OPEN_EXT = 'folder-open' as const

/** One `openTab` request. */
export interface OpenTabSeed {
  type: string
  /** Overrides the descriptor's title when given (the editor tab shows the file name). */
  title?: string
  /**
   * A file path. Meaning follows the type: the `editor` kind (the only one
   * claiming `dsh-resource://file/**`) opens its path seeds as file
   * resources; every other kind treats the path as component state — it
   * rides the navigation params onto the tab record's `path` (v0.19.2+; on
   * v0.19.0/v0.19.1 every path seed was rerouted into a file open).
   */
  path?: string
  /** A diff reference (the diff tab's content seed). */
  diff?: SidebarTab['diff']
  /**
   * The 1-based line a file reference named, for the `editor` kind (`#826`).
   * Transient like the record's own `line`: it rides the open as a navigation
   * the editor applies once (leaving preview, which renders no source lines)
   * and the record forgets it right after.
   *
   * It is applied on a CREATE; a FOCUS of an already-open tab keeps the tab
   * as it is — the same limitation the `diff` seed has.
   */
  line?: SidebarTab['line']
  /** Explicit tab id (defaults to the type). */
  id?: string
  /** A URL the tab navigates to on mount (the browser tab's seed). */
  url?: string
  /** JSON-serializable custom state carried on the minted tab (persisted across reloads; v0.12.0+). */
  meta?: unknown
  /**
   * Where the open lands: a docked panel side (`'left' | 'right' | 'top' |
   * 'bottom'`, v0.27+ for left / top), or `'side'`. Omitted, the open lands in
   * the panel of the pane the user last focused (else the bottom panel). A
   * descriptor declaring `bottomOnly` is forced into the bottom panel
   * whatever this says.
   *
   * `'side'` is the "open to the side" action: the tab lands in a SECOND,
   * freshly split pane of the right panel. A path-less editor seed is the file
   * explorer page, so `'side'` only changes where a path seed lands.
   */
  target?: DockSide | keyof typeof RETIRED_PANEL_SIDES | 'side'
  /**
   * Whether the open may FOCUS what it opens (default true). Defaults to
   * true — every consumer-facing open means "show me this". A background
   * activation passes `false` so the reader's page survives: the host places
   * the tab without the focus op, and the caller raises the unread dot in its
   * place (see `src/client/sidebar/use-host-feeds.ts`).
   */
  reveal?: boolean
  /** Apply supplied title, path and meta when the open matches an existing tab. */
  updateExisting?: boolean
}

export interface FileOpenResult {
  readonly tab: SidebarTab
  readonly created: boolean
}

/**
 * The registry service published as `ctx.betterSidebar`.
 */
export interface BetterSidebarService {
  registerTab(descriptor: TabDescriptor): () => void
  registerFileViewer(descriptor: FileViewerDescriptor): () => void
  /** Contribute a layout menu entry and optional first-open default (feature `workspacePresets`). */
  registerWorkspacePreset(preset: ExternalWorkspacePreset): () => void
  registerFileIcon(descriptor: FileIconDescriptor): () => void
  /**
   * Contribute an action to the file tree's row menu (feature `fileActions`).
   * Menu items appear in `order` (then registration) order, after the
   * built-in open/download rows and before the copy/mutation rows the tree
   * owns; `row: true` also puts a hover button on the row next to the
   * reference button. The registration is disposed with the plugin fiber.
   */
  registerFileAction(descriptor: FileActionDescriptor): () => void
  /**
   * Contribute a button to the editor's header (feature `tabActions`).
   * Buttons appear right of the built-in controls, in `order` (then
   * registration) order. The registration is disposed with the plugin fiber.
   */
  registerTabAction(descriptor: TabActionDescriptor): () => void
  getTabs(): readonly TabDescriptor[]
  getFileViewers(): readonly FileViewerDescriptor[]
  getFileIcons(): readonly FileIconDescriptor[]
  /** Every registered file action, in the order the tree renders them. */
  getFileActions(): readonly FileActionDescriptor[]
  /** Every registered tab action, in the order the header renders them. */
  getTabActions(): readonly TabActionDescriptor[]
  /**
   * Find a SPECIFIC registered file icon for a path (priority desc, then
   * registration order): a `names` match first, then an `exts` match.
   * Catch-alls (`exts: []`) and folder registrations (`'folder'`/
   * `'folder-open'`) are not consulted — this answers "did a registration
   * claim this exact name or extension". Consumers should prefer
   * `fileIcon`/`folderIcon`, which run the whole fallback chain.
   */
  matchFileIcon(path: string): FileIconDescriptor | undefined
  /**
   * Find the registered icon for DIRECTORY rows (priority desc, then
   * registration order): a `folderNames` match on `name` first (pass the
   * directory's basename), then the `'folder'`/`'folder-open'` reserved
   * exts by `open`. Undefined = fall back to the built-in VSCodicons folder
   * glyphs.
   */
  matchFolderIcon(open: boolean, name?: string): FileIconDescriptor | undefined
  /**
   * The authoritative FILE icon for a path (feature `fileIcons`), running
   * the whole chain with per-factory crash isolation:
   * 1. a specific registered name or extension (priority desc, registration
   *    order),
   * 2. the best registered global default (`exts: []`, priority desc) — an
   *    external plugin that registers a catch-all owns every row the host's
   *    classifier would otherwise draw,
   * 3. the host's own `FileTypeIcon` artwork (feature `fileIcons`, DSH's
   *    classifier and glyphs — the plugin ships no extension table).
   * A throwing factory is logged (console.error) and skipped — the caller
   * always gets a valid ReactNode.
   */
  fileIcon(path: string, size: number): ReactNode
  /**
   * The authoritative DIRECTORY icon for a tree row: the registered
   * `folderNames`/`'folder'`/`'folder-open'` icon (priority desc), else the
   * built-in `VscFolder`/`VscFolderOpened`. `path` is the directory's own
   * path (a theme may vary icons per directory); `open` reaches the factory
   * so one descriptor can render both states. Same crash isolation as
   * `fileIcon`.
   */
  folderIcon(path: string, open: boolean, size: number): ReactNode
  /** Find a tab descriptor by id (undefined if not registered). */
  getTab(id: string): TabDescriptor | undefined
  /**
   * Whether a tab type is enabled in the side card prefs. An absent
   * `tabsEnabled[id]` entry means enabled — only an explicit `false`
   * disables the type (hidden from the + menu, `openTab` refuses, and
   * derived flows gate on it).
   *
   * A `hidden: true` type is ALWAYS enabled: it has no + menu row and no
   * native guide entry, so the side-card inventory offers no switch for it —
   * and none of the paths that open it (a diff's "expand to page", a remote
   * plugin's file open) has a visible state the user could read. The entry is
   * ignored rather than honoured so a value written by an older build cannot
   * keep silently refusing those opens (#1009).
   */
  isTabEnabled(id: string): boolean
  /** Whether a file viewer is enabled (absent `viewersEnabled[id]` = enabled). */
  isViewerEnabled(id: string): boolean
  /**
   * Find a file viewer for a path (priority desc; detect first, then exts).
   * Disabled viewers are skipped, so files fall through to the next match.
   */
  matchFileViewer(path: string, head?: Uint8Array): FileViewerDescriptor | undefined
  /**
   * Open a tab (used by external tabs and the + menu). `title` overrides
   * the descriptor's title when given (the editor tab shows the file name);
   * when the descriptor provides `createTab` it mints the tab itself and
   * `title`/`path`/`id` are ignored. `url` lands the tab with its `path`
   * pre-set to the URL (the browser tab's navigation seed; the caller
   * usually pairs it with a hostname `title`). A disabled tab type is a
   * no-op.
   *
   * `scope` (v0.12.0+) targets a specific session: when given, the open
   * lands in THAT session's sidebar state (loading it if it has none yet)
   * without switching the UI's active session; when absent the open lands
   * in the currently active session (the pre-0.12 behavior).
   *
   * Every open lands in one of the plugin's own docked panels (the `target`
   * side, else the panel of the last-focused pane, else the bottom panel)
   * and opens that panel unless `reveal: false`.
   *
   * Note: `available` gates the + menu's disabled state only — it does NOT
   * refuse `openTab` (only the settings disable switch does).
   */
  openTab(seed: OpenTabSeed, scope?: SessionScope, placement?: DockTabPlacement): void
  /**
   * Close a tab by id (fires descriptor.onClose). An unknown tab id is a
   * strict no-op (no state churn, no callbacks). `scope` (v0.12.0+) rides
   * to the callback (its optional cwd included); absent, the callback gets
   * `{ sessionId }` of the active session.
   *
   * v0.26.0+: a scope naming a session that is **not the one on screen** closes
   * the row in THAT session's layout through the targeted channel (no publish,
   * no notify), which is how the file tree's delete reconciliation reaches a
   * background conversation's pages. Without a scope nothing changes.
   */
  closeTab(tabId: string, scope?: SessionScope): void
  /** Test membership before binding an asynchronous result to a tab. */
  hasTab?(tabId: string, sessionId: string): boolean
  /** Subscribe to registry changes (register/dispose). */
  subscribe(listener: () => void): () => void
  /** The plugin version this service instance was built from ('0.12.0'). */
  readonly version: string
  /**
   * Monotonic capability list (v0.12.0+): 'badge' | 'tabLifecycle' |
   * 'updateTab' | 'openFile' | 'targetedOpen' | 'stateSubscription' |
   * 'tabMeta' | 'pluginSettings'. Features are never removed — consumers
   * gate new API usage on membership.
   */
  readonly features: readonly string[]
  /**
   * The current sidebar snapshot: the active session id, its state (panel
   * geometry, open tabs, expansions), and the side card prefs (v0.12.0+).
   * `state`/`sessionId` are undefined until a session becomes active.
   */
  getSnapshot(): SidebarSnapshot
  /** Subscribe to snapshot changes (session switch, state changes, prefs changes). Returns the disposer. */
  subscribeState(listener: () => void): () => void
  /**
   * Update the display fields of one open tab (title / path / meta) without
   * re-opening it; a missing tab id is a no-op. `sessionId` names the
   * session the tab lives in — tab ids are only unique within one session's
   * layout, so a component that knows its scope should pass it; omitted, the
   * id resolves against the session on screen.
   * A **path change is a new open**: the transient landing line a reference
   * carried (#826) is dropped with it, because that line belongs to the
   * navigation that delivered the file — an in-place switch or a rename that
   * kept it would send the next file to the previous file's line.
   *
   * v0.26.0+: a `sessionId` that is **not the session on screen** patches that
   * session's own layout through the targeted channel (no publish, no notify —
   * the same route a targeted `openTab(seed, scope)` takes), so the file tree's
   * rename reconciliation reaches a background conversation's pages instead of
   * resolving them against the active session. The active session keeps the
   * publishing path, and an omitted `sessionId` behaves exactly as before.
   */
  updateTab(tabId: string, patch: { title?: string; path?: string; meta?: unknown }, sessionId?: string): void
  /**
   * Activate an open tab (the tab-bar activation path; fires
   * descriptor.onActivate). An unknown tab id is a strict no-op. `scope`
   * (v0.12.0+) rides to the callback like `closeTab`'s.
   */
  activateTab(tabId: string, scope?: SessionScope): void
  /**
   * Open a file in the sidebar editor of `scope`'s session (title defaults to
   * the file name). `options.line` lands the viewer on that 1-based source
   * line (a quote chip's click-through); `options.lineEnd` extends the
   * landing flash through that line, so the quoted span reads at a glance.
   */
  openFile(scope: SessionScope, path: string, title?: string, options?: DockTabPlacement & { line?: number; lineEnd?: number }): FileOpenResult | Promise<FileOpenResult | undefined> | undefined
  /** Check a path before changing an existing editor or opening a direct split. */
  checkFileOpen?(scope: SessionScope, path: string): Promise<boolean>
  /**
   * Resolve one of the plugin's own host routes (`sidebar/api/fs.read`) into
   * an absolute URL the page can fetch even when the GUI is served under a
   * reverse-proxy directory (v0.25.0+; `features` contains 'hostRouteUrl').
   *
   * Never build these URLs with a leading slash yourself: that pins the
   * request to the ORIGIN ROOT, so `/proxy/<port>/sidebar/api/…` leaves the
   * prefix and 404s (and a desktop shell's `dsh-app://` origin is not
   * reachable at all). `path` is taken with or without a leading slash.
   */
  hostRouteUrl(path: string): string
  /**
   * Retire one session's "new page" dot for a tab type — the reader just
   * looked at that page. A type that is not marked is a strict no-op, so a
   * carrier can call this on every visibility change without churning the
   * store.
   *
   * The mark itself is raised by the plugin's own background activation; this
   * is the retirement half a carrier that renders a marked tab needs. The
   * plugin's own panels retire their marks through {@link activateTab}
   * instead (a click there IS an activation).
   */
  clearUnread(type: TabType, sessionId: string): void
}

/** The file name of a path (both separators). */
function baseNameOf(path: string): string {
  const at = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'))
  return at === -1 ? path : path.slice(at + 1)
}

/**
 * Find the tab type that claims an intercepted external-link URL (v0.13.0+).
 * Walks the descriptors in REGISTRATION order and returns the first one
 * that declares `urlTarget` and matches `url`; a throwing predicate is
 * swallowed (console.error, type skipped) so one broken plugin can never
 * break the whole link pipeline. The caller passes the ENABLED tab
 * descriptors (enablement is the caller's prefs domain — filter
 * `service.getTabs()` through `tabsEnabled` before matching) and falls
 * back to the built-in browser tab when nothing claims the URL (the
 * browser never declares `urlTarget` itself, so it can never shadow a
 * plugin claim).
 */
export function matchUrlTarget(tabs: readonly TabDescriptor[], url: URL): TabDescriptor | undefined {
  for (const tab of tabs) {
    if (tab.urlTarget === undefined) continue
    let claimed: boolean
    try {
      claimed = tab.urlTarget(url) === true
    } catch (error) {
      console.error('[dsh-better-sidebar] urlTarget error:', error)
      continue
    }
    if (claimed) return tab
  }
  return undefined
}

/**
 * The plugin version this service instance reports. Keep in lockstep with
 * `package.json`'s version — `tests/service.spec.ts` asserts the pair.
 */
export const SIDEBAR_SERVICE_VERSION = '0.33.0'

/**
 * Monotonic capability list consumers use to gate new API usage (features
 * are never removed). Each string names a v0.12.0+ capability:
 * - 'badge': TabDescriptor.badge
 * - 'tabLifecycle': TabDescriptor.onOpen/onActivate/onClose
 * - 'updateTab': BetterSidebarService.updateTab
 * - 'openFile': BetterSidebarService.openFile
 * - 'targetedOpen': BetterSidebarService.openTab(seed, scope?)
 * - 'stateSubscription': getSnapshot/subscribeState
 * - 'tabMeta': SidebarTab.meta (seeds, createTab, updateTab, persistence)
 * - 'pluginSettings': SidebarSettingsDeclaration.pluginToggles/render
 * - 'urlTarget' (v0.13.0): TabDescriptor.urlTarget (external-link claims)
 * - 'settingSelect': SidebarSettingToggle type 'select' (options/multi)
 * - 'fileIcons' (v0.19.0): registerFileIcon/getFileIcons/matchFileIcon —
 *   external file-tree icons overriding the built-in glyphs, matched by
 *   extension (`exts`), exact file name (`names`), or directory name
 *   (`folderNames`).
 * - 'rightActions' (v0.25.0): TabDescriptor.rightActions — the active tab's
 *   right-aligned action area rendered at the tab strip's right end.
 * - 'settingPatterns': SidebarSettingToggle type 'patterns' (editable
 *   string-list row, committed as one string[] value).
 * - 'fileActions' (v0.31.0): registerFileAction/getFileActions — external
 *   contributions to the file tree's row menu (and, with `row: true`, a
 *   hover button on the row). The callback is client-side only: the tree
 *   supplies the entry point and the error strip, the owner does the work.
 * - 'tabActions' (v0.31.0): registerTabAction/getTabActions — external buttons
 *   in the editor header (right of save/reload/tree). Same contract as
 *   `fileActions`: the header supplies the entry point, the owner does the
 *   work.
 * - 'workspacePresets': registerWorkspacePreset — layout menu and first-open defaults.
 *
 * v0.19.0 REMOVED 'floatWindows': the free-window feature is gone (DSH 0.1.5
 * owns the right column, so the plugin keeps only its bottom workbench).
 * Consumers must not gate on it any more.
 */
export const SIDEBAR_FEATURES = [
  'badge',
  'tabLifecycle',
  'updateTab',
  'openFile',
  'targetedOpen',
  'stateSubscription',
  'tabMeta',
  'pluginSettings',
  'urlTarget',
  'settingSelect',
  'fileIcons',
  'rightActions',
  'settingPatterns',
  'hostRouteUrl',
  'fileActions',
  'tabActions',
  'workspacePresets',
  'workspaceTabs',
] as const

/** Run one plugin callback; a throw is logged and never breaks the caller. */
function safeCall(fn: () => void): void {
  try {
    fn()
  } catch (error) {
    console.error('[dsh-better-sidebar] plugin callback error:', error)
  }
}

/** Default landing is owned by the registration, independent of the plugin package. */
export function tabSurface(descriptor: Pick<TabDescriptor, 'surface'>, tab: SidebarTab): 'tool' | 'content' {
  return typeof descriptor.surface === 'function' ? descriptor.surface(tab) : descriptor.surface ?? 'tool'
}

function tabDedupeKey(descriptor: TabDescriptor): ((tab: SidebarTab) => string | undefined) | undefined {
  const single = descriptor.single === true || (descriptor.single !== false && descriptor.dedupeKey === undefined && !isMultipleTab(descriptor))
  return single ? () => descriptor.id : descriptor.dedupeKey
}

/**
 * Whether one tab type opts into independent page occurrences.
 * @param descriptor - the registered descriptor.
 * @returns the current flag, evaluating a dynamic predicate.
 */
export function isMultipleTab(descriptor: Pick<TabDescriptor, 'multiple'>): boolean {
  const multiple = descriptor.multiple
  return typeof multiple === 'function' ? multiple() : multiple === true
}

/**
 * Create one BetterSidebar service bound to a store. The service owns the
 * tab/viewer registries (Map + listener set) and proxies openTab/closeTab
 * to the store's reducer. One instance per client plugin activation.
 */
export function createBetterSidebarService(
  store: SidebarStore,
  closeNativeTab?: (sessionId: string, tabId: string) => boolean,
  resolveFileOpen?: (scope: SessionScope, path: string) => Promise<string | undefined>,
): BetterSidebarService {
  const tabs = new Map<string, TabDescriptor>()
  const viewers = new Map<string, FileViewerDescriptor>()
  const fileIcons = new Map<string, FileIconDescriptor>()
  const fileActions = new Map<string, FileActionDescriptor>()
  const tabActions = new Map<string, TabActionDescriptor>()
  const listeners = new Set<() => void>()

  const notify = (): void => {
    for (const fn of [...listeners]) fn()
  }

  const subscribe = (listener: () => void): (() => void) => {
    listeners.add(listener)
    return () => { listeners.delete(listener) }
  }

  /**
   * Retire one session's unread mark for a tab type. The argument ORDER is
   * the service's own `(type, sessionId)` — this is the implementation of
   * {@link BetterSidebarService.clearUnread} and takes its parameter list
   * verbatim, so the facade cannot silently swap them.
   *
   * Named-session aware on purpose (see {@link SidebarStore.clearUnread}): the
   * current session publishes the change so both carriers re-render, while a
   * session that is not on screen is updated in place without waking the shell.
   */
  const clearUnreadFor = (type: TabType, sessionId: string): void => {
    store.clearUnread(type, sessionId)
  }

  const registerTab = (descriptor: TabDescriptor): (() => void) => {
    if (tabs.has(descriptor.id)) {
      throw new Error(`[dsh-better-sidebar] tab type "${descriptor.id}" already registered`)
    }
    tabs.set(descriptor.id, descriptor)
    notify()
    return () => {
      if (tabs.get(descriptor.id) === descriptor) {
        tabs.delete(descriptor.id)
        notify()
      }
    }
  }

  const registerFileViewer = (descriptor: FileViewerDescriptor): (() => void) => {
    if (viewers.has(descriptor.id)) {
      throw new Error(`[dsh-better-sidebar] file viewer "${descriptor.id}" already registered`)
    }
    viewers.set(descriptor.id, descriptor)
    notify()
    return () => {
      if (viewers.get(descriptor.id) === descriptor) {
        viewers.delete(descriptor.id)
        notify()
      }
    }
  }

  const getTabs = (): readonly TabDescriptor[] => Array.from(tabs.values())
  const getFileViewers = (): readonly FileViewerDescriptor[] => Array.from(viewers.values())
  const getFileIcons = (): readonly FileIconDescriptor[] => Array.from(fileIcons.values())
  const getTab = (id: string): TabDescriptor | undefined => tabs.get(id)

  const registerFileIcon = (descriptor: FileIconDescriptor): (() => void) => {
    if (fileIcons.has(descriptor.id)) {
      throw new Error(`[dsh-better-sidebar] file icons "${descriptor.id}" already registered`)
    }
    fileIcons.set(descriptor.id, descriptor)
    notify()
    return () => {
      if (fileIcons.get(descriptor.id) === descriptor) {
        fileIcons.delete(descriptor.id)
        notify()
      }
    }
  }

  const registerFileAction = (descriptor: FileActionDescriptor): (() => void) => {
    if (fileActions.has(descriptor.id)) {
      throw new Error(`[dsh-better-sidebar] file action "${descriptor.id}" already registered`)
    }
    fileActions.set(descriptor.id, descriptor)
    notify()
    return () => {
      if (fileActions.get(descriptor.id) === descriptor) {
        fileActions.delete(descriptor.id)
        notify()
      }
    }
  }

  /**
   * External actions in render order: `order` ascending, then registration
   * order (Map insertion is stable, and `Array#sort` is stable, so equal
   * orders keep the order they registered in).
   */
  const getFileActions = (): readonly FileActionDescriptor[] =>
    Array.from(fileActions.values()).sort((a, b) => (a.order ?? 0) - (b.order ?? 0))

  const registerTabAction = (descriptor: TabActionDescriptor): (() => void) => {
    if (tabActions.has(descriptor.id)) {
      throw new Error(`[dsh-better-sidebar] tab action "${descriptor.id}" already registered`)
    }
    tabActions.set(descriptor.id, descriptor)
    notify()
    return () => {
      if (tabActions.get(descriptor.id) === descriptor) {
        tabActions.delete(descriptor.id)
        notify()
      }
    }
  }

  /** External tab actions in render order — same ranking as the file rows. */
  const getTabActions = (): readonly TabActionDescriptor[] =>
    Array.from(tabActions.values()).sort((a, b) => (a.order ?? 0) - (b.order ?? 0))

  // Registrations in ranking order: priority desc, stable for equal
  // priorities (insertion order) — the same ranking `matchFileViewer` uses.
  const rankedFileIcons = (): FileIconDescriptor[] =>
    Array.from(fileIcons.values()).sort((a, b) => (b.priority ?? 0) - (a.priority ?? 0))

  // Specific registrations only: catch-alls (`exts: []`) and folder
  // registrations (`'folder'`/`'folder-open'`) are skipped, and the reserved
  // folder values never match a real file's extension. Name rules (`names`)
  // outrank extension rules. The built-in glyph map is not consulted here —
  // an undefined result IS the "fall through" signal the `fileIcon` resolver
  // acts on.
  const matchFileIcon = (path: string): FileIconDescriptor | undefined => {
    const ext = extOf(path)
    // Reserved folder values never claim a real file: `x.folder` falls
    // through to the built-in/catch-all chain like any unknown extension.
    const reserved = ext === FOLDER_EXT || ext === FOLDER_OPEN_EXT
    const name = baseName(path).toLowerCase()
    const ranked = rankedFileIcons()
    for (const d of ranked) {
      if (d.names?.some(entry => entry.toLowerCase() === name) === true) return d
    }
    if (reserved) return undefined
    for (const d of ranked) {
      if (d.exts?.includes(ext) === true) return d
    }
    return undefined
  }

  // Directory rows: a `folderNames` match on the directory's own basename
  // first, then the reserved `'folder'`/`'folder-open'` exts (a catch-all
  // never claims a directory).
  const matchFolderIcon = (open: boolean, name?: string): FileIconDescriptor | undefined => {
    const ranked = rankedFileIcons()
    if (name !== undefined) {
      const wanted = name.toLowerCase()
      for (const d of ranked) {
        if (d.folderNames?.some(entry => entry.toLowerCase() === wanted) === true) return d
      }
    }
    const want = open ? FOLDER_OPEN_EXT : FOLDER_EXT
    for (const d of ranked) {
      if (d.exts?.includes(want) === true) return d
    }
    return undefined
  }

  /** Run one registered factory; a throw is logged and returns undefined. */
  const safeIcon = (d: FileIconDescriptor, path: string, size: number, open?: boolean): ReactNode => {
    try {
      return d.icon(path, size, open)
    } catch (error) {
      console.error(`[dsh-better-sidebar] file icon factory "${d.id}" error:`, error)
      return undefined
    }
  }

  // The authoritative file-icon chain (see the interface doc): specific name
  // or extension registration → registered catch-all → the host's own
  // file-type artwork. The catch-all ranks by priority desc then registration
  // order (first wins), which is what lets an external plugin own "every
  // extension I did not name" without also owning the ones DSH draws.
  const fileIcon = (path: string, size: number): ReactNode => {
    const specific = matchFileIcon(path)
    if (specific !== undefined) {
      const icon = safeIcon(specific, path, size)
      if (icon !== undefined) return icon
    }
    for (const d of rankedFileIcons()) {
      if (d.exts !== undefined && d.exts.length === 0) {
        const icon = safeIcon(d, path, size)
        if (icon !== undefined) return icon
      }
    }
    return builtinFileIcon(path, size)
  }

  // Directory rows: registered folderNames/folder/folder-open icon, else the
  // host's folder glyph. The row's path feeds the factory (a registration may
  // vary icons per directory) and `open` lets one descriptor render both
  // states.
  const folderIcon = (path: string, open: boolean, size: number): ReactNode => {
    const registered = matchFolderIcon(open, baseName(path))
    if (registered !== undefined) {
      const icon = safeIcon(registered, path, size, open)
      if (icon !== undefined) return icon
    }
    return builtinFolderIcon(size)
  }

  // The enable switches come from the user's side card prefs (the shared
  // store the service is bound to): an absent key means enabled. A hidden
  // type is exempt — it has no side-card card (SideCardSection skips it), so
  // its prefs entry can only be a leftover from an older build and must not
  // keep refusing the programmatic opens it exists for (#1009).
  const isTabEnabled = (id: string): boolean =>
    tabs.get(id)?.hidden === true || store.getPrefs().tabsEnabled[id] !== false
  const isViewerEnabled = (id: string): boolean => store.getPrefs().viewersEnabled[id] !== false

  const matchFileViewer = (path: string, head?: Uint8Array): FileViewerDescriptor | undefined => {
    const ext = extOf(path)
    // Single pass in priority order (descending; stable for equal
    // priorities — insertion order). Each descriptor gets first refusal in
    // its own turn: `detect` (when head bytes are available) beats its own
    // `exts`, and `exts: []` is a catch-all matching any path — so the
    // catch-all `code` viewer (-100) only sees paths no higher-priority
    // descriptor claimed. Disabled viewers are skipped entirely.
    for (const v of Array.from(viewers.values()).sort(
      (a, b) => (b.priority ?? 0) - (a.priority ?? 0),
    )) {
      if (!isViewerEnabled(v.id)) continue
      // Content sniff first (only when head bytes are available).
      if (head !== undefined && v.detect !== undefined) {
        if (v.detect(path, head)) return v
        // A catch-all with detect is SNIFF-ONLY: it must not blind-claim
        // paths it never sniffed (a magic-number viewer must not swallow
        // every file before the real viewers get their turn).
        if (v.exts.length === 0) continue
      } else if (v.exts.length === 0) {
        // Blind catch-all (no detect) claims anything; a sniff-only
        // catch-all (detect defined, no head yet) yields this round.
        if (v.detect === undefined) return v
        continue
      }
      if (v.exts.includes(ext)) return v
    }
    return undefined
  }

  const commitOpenTab = (
    seed: OpenTabSeed,
    scope: SessionScope,
    placement?: DockTabPlacement,
    beforeOpen?: (path: string) => void,
  ): FileOpenResult | undefined => {
    // A type the user disabled in settings never opens — neither from the
    // + menu nor from derived flows (file opens, subagent auto-open,
    // external plugins). Already-open tabs keep rendering.
    if (!isTabEnabled(seed.type)) {
      console.warn(`[dsh-better-sidebar] tab type "${seed.type}" is disabled in the side card settings`)
      return
    }
    const descriptor = tabs.get(seed.type)
    if (descriptor === undefined) return
    // A scope targets another session: the open lands in THAT session's
    // state (loaded on demand) without switching the UI's active session.
    const targetSessionId = scope.sessionId
    const { title, path, meta } = seed
    if (path !== undefined) beforeOpen?.(path)
    const refresh = seed.updateExisting === true && (title !== undefined || path !== undefined || meta !== undefined)
    const fields = {
      ...(title === undefined ? {} : { title }),
      ...(path === undefined ? {} : { path }),
      ...(meta === undefined ? {} : { meta }),
    }
    // Focus an already-open tab of the target session that `match` claims
    // (any panel). A background open
    // (`reveal: false`) claims the match without moving focus.
    const reuseOpen = (match: (tab: SidebarTab) => boolean): SidebarTab | undefined => {
      const state = store.getSessionState(targetSessionId)
      const bottom = state === undefined ? undefined : allStateLeaves(state).flatMap(leaf => leaf.tabs).find(match)
      if (bottom === undefined) return
      const current = refresh ? { ...bottom, ...fields } : bottom
      const reveal = seed.reveal !== false
      if (refresh || reveal) {
        reduceInSession(targetSessionId, state => {
          const updated = refresh ? patchTab(state, bottom.id, fields) : state
          return reveal ? openTabInPanel(updated, DEFAULT_PANEL_SIDE, current) : updated
        })
      }
      if (reveal) {
        clearUnreadFor(bottom.type, targetSessionId)
        safeCall(() => descriptor.onActivate?.(current, scope))
      }
      return current
    }
    // A thread is one conversation across every panel. Opening its history
    // entry must not duplicate it in another panel (closing either copy
    // would otherwise archive the thread still displayed by the first).
    if (isMultipleTab(descriptor) && descriptor.dedupeKey !== undefined && seed.meta !== undefined) {
      const candidate: SidebarTab = { id: seed.id ?? seed.type, type: seed.type, title: seed.title ?? '', meta: seed.meta }
      const key = descriptor.dedupeKey(candidate)
      if (key !== undefined) {
        const match = (tab: SidebarTab): boolean => tab.type === seed.type && descriptor.dedupeKey?.(tab) === key
        const tab = reuseOpen(match)
        if (tab !== undefined) return { tab, created: false }
      }
    }
    // Whether this open targets a session that is NOT the one on screen: a
    // targeted open must not auto-expand panels the user cannot see (the
    // expansion is about landing "in sight" for the CURRENT viewer).
    const activeSessionId = store.getSnapshot().sessionId
    const targetsInactiveSession = targetSessionId !== activeSessionId
    // Lifecycle capture: `created` when the open minted a NEW tab (a
    // dedupe/id-safety-net focus is an ACTIVATION, not an open).
    let created: SidebarTab | undefined
    let activated: SidebarTab | undefined
    const resolveSide = (state: SidebarState): DockSide => {
      if (seed.target === 'center') return state.panels.center !== undefined ? 'center' : DEFAULT_PANEL_SIDE
      if (seed.target === 'side') return SIDE_OPEN_SIDE
      if (seed.target !== undefined) return seed.target in RETIRED_PANEL_SIDES ? RETIRED_PANEL_SIDES[seed.target as keyof typeof RETIRED_PANEL_SIDES] : seed.target as DockSide
      if (descriptor.bottomOnly === true) return BOTTOM_ONLY_SIDE
      return activeSide(state)
    }
    const land = (state: SidebarState, tab: SidebarTab): SidebarState => {
      if (refresh && tabOpenIn(state, tab.id)) state = patchTab(state, tab.id, fields)
      if (placement !== undefined) return openDockTab(state, tab, placement)
      if (state.panels.center !== undefined) {
        if (seed.target === 'side') {
          return openContentInCenter(state, tab, { reveal: seed.reveal, forceSplit: true })
        }
        if (seed.target === undefined && tabSurface(descriptor, tab) === 'content') {
          return openContentInCenter(state, tab, { reveal: seed.reveal })
        }
      }
      if (descriptor.bottomOnly !== true && seed.target === undefined && state.activePane !== null) {
        const container = containerOfPane(state, state.activePane)
        if (container?.kind === 'float') {
          return openTabInFloat(state, container.floatId, tab, { reveal: seed.reveal, preferPaneId: state.activePane })
        }
      }
      const side = resolveSide(state)
      if (seed.target === 'side') return openTabBeside(state, side, tab, 'row')
      return openTabInPanel(state, side, tab, { reveal: seed.reveal })
    }
    const reducer = (state: SidebarState): SidebarState => {
      // Let the descriptor mint the tab (and any state patch it owns).
      let tab: SidebarTab
      let next: SidebarState
      if (descriptor.createTab !== undefined) {
        const result = descriptor.createTab(state, seed)
        if (result === null) return state
        tab = { ...result.tab, ...(seed.updateExisting === true ? fields : meta === undefined ? {} : { meta }) }
        next = applyDedupe(state, tab, descriptor, land)
        if (result.patch !== undefined) next = { ...next, ...result.patch }
      } else {
        tab = {
          id: seed.id ?? (isMultipleTab(descriptor) ? mintTabId() : seed.type),
          type: seed.type,
          // A caller-provided title wins (the editor shows the file name);
          // otherwise the descriptor's (possibly i18n) title is the default.
          title: seed.title ?? (typeof descriptor.title === 'function' ? descriptor.title() : descriptor.title),
          ...(seed.path !== undefined ? { path: seed.path } : {}),
          ...(seed.diff !== undefined ? { diff: seed.diff } : {}),
          // The landing line, when this open came from a file reference
          // (`a.c#L131` — #826); the editor spends it on arrival.
          ...(seed.line !== undefined ? { line: seed.line } : {}),
          ...(seed.meta !== undefined ? { meta: seed.meta } : {}),
        }
        next = applyDedupe(state, tab, descriptor, land)
      }
      // Classify the landing against the INPUT state FIRST: a FOCUS fires
      // onActivate with the tab that is active NOW; a real creation fires
      // onOpen with the minted tab.
      const dedupeKey = tabDedupeKey(descriptor)
      const key = dedupeKey?.(tab)
      const inputTabs = allStateLeaves(state).flatMap(leaf => leaf.tabs)
      const existedByKey = key !== undefined
        && inputTabs.some(candidate => candidate.type === tab.type && dedupeKey!(candidate) === key)
      const existedById = tabOpenIn(state, tab.id)
      const isCreation = !existedByKey && !existedById
      let landed: SidebarState = next
      if (seed.url !== undefined && isCreation) {
        landed = patchTab(next, tab.id, {
          path: seed.url,
          ...(seed.title !== undefined ? { title: seed.title } : {}),
        })
      }
      if (isCreation) {
        const landedTabs = allStateLeaves(landed).flatMap(leaf => leaf.tabs)
        created = landedTabs.find(candidate => candidate.id === tab.id) ?? tab
      } else {
        const candidates = allStateLeaves(landed).flatMap(leaf => leaf.tabs)
        activated = key !== undefined
          ? candidates.find(candidate => candidate.type === tab.type && dedupeKey!(candidate) === key)
          : candidates.find(candidate => candidate.id === tab.id)
        activated ??= tab
      }
      if (seed.reveal === false) {
        return landed
      }
      const targetTabId = (created ?? activated ?? tab).id
      const loc = stateLeafWithTab(landed, targetTabId)
      if (loc?.container.kind !== 'panel') return landed
      return updatePanel(landed, loc.container.side, { open: true })
    }
    // A scope targeting ANOTHER session lands the open there without
    // switching the UI; a scope naming the active session (or no scope)
    // takes the regular reduce path so the UI notifies and re-renders.
    if (targetsInactiveSession) {
      store.reduceFor(scope.sessionId, reducer)
    } else {
      store.reduce(reducer)
    }
    if (created !== undefined) safeCall(() => descriptor.onOpen?.(created!, scope))
    else if (activated !== undefined && (seed.updateExisting !== true || seed.reveal !== false)) {
      safeCall(() => descriptor.onActivate?.(activated!, scope))
    }
    const tab = created ?? activated
    return tab === undefined ? undefined : { tab, created: created !== undefined }
  }

  const openTabAfterCheck = (
    seed: OpenTabSeed,
    scope?: SessionScope,
    placement?: DockTabPlacement,
    beforeOpen?: (path: string) => void,
  ): FileOpenResult | Promise<FileOpenResult | undefined> | undefined => {
    const targetSessionId = scope?.sessionId ?? store.getSnapshot().sessionId
    if (targetSessionId === undefined) return
    const targetScope = scope ?? { sessionId: targetSessionId }
    if (seed.type === 'editor' && seed.path && resolveFileOpen !== undefined && isTabEnabled(seed.type) && tabs.has(seed.type)) {
      return resolveFileOpen(targetScope, seed.path).then(path => {
        if (path === undefined) return
        // The editor reads from its session scope. Keep an explicitly selected
        // repository's resolved path so it cannot be resolved against another checkout.
        const file = targetScope.repoRoot && path !== seed.path
          ? { ...seed, path, id: seed.id === `editor:${seed.path}` ? `editor:${path}` : seed.id }
          : seed
        return commitOpenTab(file, targetScope, placement, beforeOpen)
      })
    }
    return commitOpenTab(seed, targetScope, placement, beforeOpen)
  }

  /**
   * Apply a store mutation in the session it names.
   *
   * A session that is not on screen takes the TARGETED channel (`reduceFor`),
   * the same one a targeted `openTab(seed, scope)` uses: it writes that
   * session's own state and persists it without touching the published
   * snapshot. The publishing channel cannot stand in for it — the row is not in
   * the ACTIVE session's tree, so the reduce is a silent no-op at best, and
   * patching a same-numbered row of the active session is the other possible
   * outcome. The active session keeps the publishing path so the shell
   * re-renders with the new title/path.
   */
  const reduceInSession = (sessionId: string, reducer: (state: SidebarState) => SidebarState): void => {
    if (sessionId === store.getSnapshot().sessionId) store.reduce(reducer)
    else store.reduceFor(sessionId, reducer)
  }

  const closeTab = (tabId: string, scope?: SessionScope): void => {
    const sessionId = scope?.sessionId ?? store.getSnapshot().sessionId
    if (sessionId !== undefined && closeNativeTab !== undefined) {
      try {
        if (closeNativeTab(sessionId, tabId)) return
      } catch (error) {
        console.error('[dsh-better-sidebar] native tab close failed:', error)
        return
      }
    }
    let closed: SidebarTab | undefined
    const closeOne = (state: SidebarState): SidebarState => {
      // Unknown tab ids are a strict no-op: no state churn, no notify, no
      // pointless localStorage rewrite (mirrors updateTab's short-circuit).
      if (!tabOpenIn(state, tabId)) return state
      const paneId = findPaneIdOf(state, tabId)
      const loc = stateLeafWithTab(state, tabId)
      closed = loc?.leaf.tabs.find(tab => tab.id === tabId)
      return closeTabReducer(state, paneId, tabId)
    }
    // The row lives in ITS session's tree: an explicit scope that is not on
    // screen has to close it there (see `reduceInSession`).
    if (sessionId === undefined) store.reduce(closeOne)
    else reduceInSession(sessionId, closeOne)
    if (closed !== undefined) {
      const sessionId = scope?.sessionId ?? store.getSnapshot().sessionId
      if (sessionId !== undefined) {
        const descriptor = tabs.get(closed.type)
        // An explicit scope (with its optional cwd) rides to the callback.
        safeCall(() => descriptor?.onClose?.(closed!, scope ?? { sessionId }))
      }
    }
  }

  /** The snapshot the store publishes (state/prefs carry the active session). */
  const getSnapshot = (): SidebarSnapshot => store.getSnapshot()

  /** Store changes: session switch, state mutations, prefs writes. */
  const subscribeState = (listener: () => void): (() => void) => store.subscribe(listener)

  /** Patch an open tab's display fields (a missing tab id is a no-op). */
  const updateTab = (
    tabId: string,
    patch: { title?: string; path?: string; meta?: unknown },
    sessionId?: string,
  ): void => {
    const patchOne = (state: SidebarState): SidebarState => patchTab(state, tabId, {
      ...(patch.title !== undefined ? { title: patch.title } : {}),
      ...(patch.path !== undefined ? { path: patch.path } : {}),
      ...(patch.meta !== undefined ? { meta: patch.meta } : {}),
    })
    // A named session that is not on screen is patched in ITS own state (a
    // background conversation's file page under a rename — see
    // `reduceInSession`); without one the current session keeps the publishing
    // path it always had.
    if (sessionId === undefined) store.reduce(patchOne)
    else reduceInSession(sessionId, patchOne)
  }

  /** Activate an open tab (the tab-bar activation path; fires onActivate). */
  const activateTab = (tabId: string, scope?: SessionScope): void => {
    // Activating a tab is the reader LOOKING at that page, so it retires the
    // unread dot of the activated tab's type (below, once the store resolved
    // the record). An unknown id clears nothing.
    let activated: SidebarTab | undefined
    store.reduce((state) => {
      // Unknown tab ids are a strict no-op (no state churn / notify).
      if (!tabOpenIn(state, tabId)) return state
      const paneId = findPaneIdOf(state, tabId)
      const loc = stateLeafWithTab(state, tabId)
      activated = loc?.leaf.tabs.find(tab => tab.id === tabId)
      return activateTabReducer(state, paneId, tabId)
    })
    if (activated !== undefined) {
      const sessionId = scope?.sessionId ?? store.getSnapshot().sessionId
      if (sessionId !== undefined) {
        clearUnreadFor(activated.type, sessionId)
        const descriptor = tabs.get(activated.type)
        // An explicit scope (with its optional cwd) rides to the callback.
        safeCall(() => descriptor?.onActivate?.(activated!, scope ?? { sessionId }))
      }
    }
  }

  /** Open a file in the sidebar editor of `scope`'s session (title defaults
   *  to the file name; the tab id is path-derived, like the internal
   *  open-path interception, so distinct files open side by side).
   *
   *  The seed always lands as an `editor` tab in the plugin's own panels;
   *  the editor host routes the file to a matching file viewer itself.
   *
   *  `options.line` rides the seed's own landing line (#826) and
   *  `options.lineEnd` arms the landing flash's span through the side channel
   *  in line-target.ts — the host's resource parameter map declares `line`
   *  only, and smuggling a second key through host-owned params would work
   *  exactly until upstream tightened that shape. */
  const openFile: BetterSidebarService['openFile'] = (scope, path, title, options) => {
    const line = options?.line
    const placement = options?.paneId !== undefined || options?.destination !== undefined || options?.preferNewPane ? options : undefined
    return openTabAfterCheck({
      type: 'editor',
      title: title ?? baseNameOf(path),
      path,
      id: `editor:${path}`,
      ...(line === undefined ? {} : { line }),
    }, scope, placement, line === undefined ? undefined : openedPath => armLineEnd(openedPath, line, options?.lineEnd))
  }

  const service: BetterSidebarService = {
    registerTab,
    registerFileViewer,
    registerWorkspacePreset: preset => store.registerWorkspacePreset(preset),
    registerFileIcon,
    registerFileAction,
    registerTabAction,
    getTabs,
    getFileViewers,
    getFileIcons,
    getFileActions,
    getTabActions,
    matchFileIcon,
    matchFolderIcon,
    fileIcon,
    folderIcon,
    getTab,
    isTabEnabled,
    isViewerEnabled,
    matchFileViewer,
    openTab: (seed, scope, placement) => { void openTabAfterCheck(seed, scope, placement) },
    closeTab,
    hasTab: (tabId, sessionId) => {
      const state = store.getSessionState(sessionId)
      return state !== undefined && tabOpenIn(state, tabId)
    },
    subscribe,
    version: SIDEBAR_SERVICE_VERSION,
    features: SIDEBAR_FEATURES,
    getSnapshot,
    subscribeState,
    updateTab,
    activateTab,
    openFile,
    checkFileOpen: resolveFileOpen === undefined ? undefined : async (scope, path) => await resolveFileOpen(scope, path) !== undefined,
    hostRouteUrl: (path: string): string => resolveHostRoute(path).href,
    clearUnread: clearUnreadFor,
  }
  return service
}

/**
 * Apply dedup: if a tab whose `dedupeKey` matches an existing tab of the
 * same type exists, focus it; otherwise land the tab through `land` (the id
 * safety net + landing are that reducer's job — not re-implemented here).
 * `single: true` resolves to the id-key sugar when no explicit key is given.
 */
function applyDedupe(
  state: SidebarState,
  tab: SidebarTab,
  descriptor: TabDescriptor,
  land: (state: SidebarState, tab: SidebarTab) => SidebarState,
): SidebarState {
  if (descriptor.lifetime !== undefined) tab = { ...tab, sessionOnly: descriptor.lifetime === 'session' }
  const dedupeKey = tabDedupeKey(descriptor)
  const key = dedupeKey?.(tab)
  if (key !== undefined) {
    for (const leaf of allStateLeaves(state)) {
      const existing = leaf.tabs.find(t => t.type === tab.type && dedupeKey!(t) === key)
      if (existing !== undefined) return land(state, tab.line === undefined ? existing : { ...existing, line: tab.line })
    }
  }
  return land(state, tab)
}

/** Find which pane hosts a tab id ('' if none). */
function findPaneIdOf(state: SidebarState, tabId: string): string {
  for (const leaf of allStateLeaves(state)) {
    if (leaf.tabs.some(t => t.id === tabId)) return leaf.id
  }
  return state.activePane ?? ''
}
