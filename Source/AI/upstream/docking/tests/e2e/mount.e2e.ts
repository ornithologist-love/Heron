/**
 * Headless-render mount lane: prove the npm-packed plugin mounts into a real
 * `dsh web` instance and renders without crashing the shell.
 *
 * The server is NOT started here — `scripts/e2e-mount.sh` boots `dsh web`
 * (with the plugin mounted through the official `dsh plugin add` channel) and
 * injects the base URL via `DSH_E2E_URL`. This spec:
 *
 *  1. seeds one workspace + one session through the host's own RPC surface
 *     (the same `workspace.create` / `session.create` calls the UI makes),
 *     so the sidebar has a real session to render;
 *  2. loads the page in headless Chromium and asserts the shell and the
 *     plugin's `[data-dsh-better-sidebar]` host mount;
 *  3. asserts the plugin's crash markers never appear (no RenderBoundary /
 *     fail() strips, no `pageerror`, no plugin-prefixed console errors);
 *  4. expands DSH's native right Sidebar, sweeps every tab type the COMPOSED
 *     guide offers (the plugin's own Files / Changes / Tasks / Side chat, plus
 *     whatever the host contributes — its own terminal and browser tab types
 *     when those packages are mounted) through its guide page, and then opens
 *     seeded files through the Files window's tree (separate mode: each file
 *     opens its own new tab, the seeded home "Files" tab stays the explorer),
 *     while response waits armed before goto prove the lazily-fetched editor
 *     chunk (client-editor.js) loaded.
 *
 * Deterministic by construction: every wait is on a DOM/network marker, the
 * suite is serial (one server instance), and any crash trips the very next
 * assertion.
 */
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test, expect, type APIRequestContext, type Page } from '@playwright/test'
import { PAGE_URL, composerEditable, createHostApi, dismissOnboarding, gotoPage, hostRpc, sendFirstMessage, sidebarApi } from './host'

/** Workspace the sidebar renders against (created by the lane's seeding). */
const WORKSPACE_PATH = process.env.DSH_E2E_WORKSPACE ?? join(tmpdir(), 'dsh-e2e-workspace')

/** A file seeded into the workspace, opened through the Files window's tree to
 *  exercise the file-open path (editor chunk = client-editor.js). */
const SEEDED_FILE = 'hello.txt'

/** A Markdown source file used by the file-open and quote actions. */
const SEEDED_MD_FILE = 'diagram.md'

/** A CRLF document for exercising the Code fallback. */
const SEEDED_README_FILE = 'readme-style.md'
const SEEDED_README_SOURCE = [
  '# Readme Style',
  '',
  '**Fixture bold**',
  '',
  'Editable marker.',
  '',
].join('\r\n')

/**
 * The plugin's crash markers. The client mounts inside an error boundary that
 * renders a strip whose text starts with these prefixes instead of crashing
 * (see src/client/index.tsx `fail()` and src/client/RenderBoundary.tsx).
 */
const CRASH_STRIP_PATTERNS = [/^dsh-better-sidebar:/, /^\[dsh-better-sidebar\]/]

/**
 * The tab types the plugin itself contributes, plus the host-owned kind the
 * guide is asserted to still offer.
 *
 * `terminal` is DSH's own right-Sidebar type: this plugin deliberately ships
 * neither terminal nor browser (it used to own both), so the guide must show
 * exactly ONE `terminal` entry when the host mounts that package — a second
 * entry would mean the plugin is shadowing the host again.
 *
 * `browser` is deliberately NOT in this list and is asserted ABSENT below: DSH
 * 0.1.7 disables `@deepseek-ai/dsh-client-ui-sidebar-browser` outside the
 * desktop profile ("Web profiles opt in; Desktop retains sandboxed HTTP(S)
 * Browser tabs"), and every lane here drives the web profile. Listing it would
 * demand a guide entry the host itself has stopped offering.
 */
const PLUGIN_TABS = ['files', 'git', 'subagent', 'sidechat'] as const
const HOST_OWNED_TABS = ['terminal'] as const
const NATIVE_TABS: readonly string[] = [...PLUGIN_TABS, ...HOST_OWNED_TABS]

let api: APIRequestContext
/** The seeded session id (captured by seedSession; the Side Chat smoke's parent). */
let seededSessionId: string

/** Seed a workspace, session and files for the editor through the host's unary RPC surface. */
async function seedSession(): Promise<void> {
  mkdirSync(WORKSPACE_PATH, { recursive: true })
  writeFileSync(join(WORKSPACE_PATH, SEEDED_FILE), 'hello from the mount lane\n')
  // A Markdown file with source available for the quote actions.
  writeFileSync(join(WORKSPACE_PATH, SEEDED_MD_FILE), [
    '# Diagram',
    '',
    '```mermaid',
    'graph TD',
    '  A[Hello] --> B[World]',
    '```',
    '',
    'tail text',
    '',
  ].join('\n'))
  writeFileSync(join(WORKSPACE_PATH, SEEDED_README_FILE), SEEDED_README_SOURCE)
  // Seeded through the lanes' dual-protocol RPC helper (./host): 0.1.1-rc.x
  // dot endpoints first, 0.1.2-alpha.1+ slash endpoints on 404 fallback, and
  // the request context carries the auth cookie when the launch URL had a
  // one-time token.
  const workspace = await hostRpc<{ workspace: { workspaceId: string } }>(api, 'workspace.create', { path: WORKSPACE_PATH })
  const session = await hostRpc<{ sessionId: string }>(api, 'session.create', { workspaceId: workspace.value.workspace.workspaceId })
  seededSessionId = session.value.sessionId
}

test.beforeAll(async () => {
  api = await createHostApi()
  await seedSession()
})


test.afterAll(async () => {
  await api?.dispose()
})

/** Set the side-chat page mode through the scratch profile's settings route. */
async function setSidechatTabs(mode: 'single' | 'multiple'): Promise<void> {
  const current = await api.post(sidebarApi('settings.get'), { data: {} })
  expect(current.ok(), `settings.get: ${current.status()}`).toBe(true)
  const body = await current.json() as { value?: { pluginSettings?: Record<string, Record<string, unknown>> } }
  const pluginSettings = {
    ...(body.value?.pluginSettings ?? {}),
    sidechat: { ...(body.value?.pluginSettings?.sidechat ?? {}), tabs: mode },
  }
  const update = await api.post(sidebarApi('settings.update'), { data: { patch: { pluginSettings } } })
  expect(update.ok(), `settings.update (sidechat tabs): ${update.status()} ${await update.text()}`).toBe(true)
}

/** Stub creation so the tab identity stays deterministic across reload. */
async function stubSidechat(page: Page): Promise<() => number> {
  let starts = 0
  await page.route('**/sidebar/api/sidechat.start', async route => {
    await route.fulfill({ json: { ok: true, value: { childId: `test-thread-${++starts}` } } })
  })
  return () => starts
}

test('sidechat default: repeated guide opens keep the one shared page', async ({ page }) => {
  await setSidechatTabs('single')
  const sidechat = await stubSidechat(page)
  await page.goto(PAGE_URL, { waitUntil: 'domcontentloaded' })
  await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached({ timeout: 90_000 })
  await dismissOnboarding(page)
  await sendFirstMessage(page)
  await page.locator('[data-sidebar-right-expand]').first().click()
  await page.locator('[data-sidebar-right-guide-entry="sidechat"]').click()
  await expect.poll(() => sidechat()).toBe(1)
  const tabs = page.locator('[data-sidebar-right-panel] [role="tab"]')
  const initial = await tabs.count()
  await page.locator('[data-dockkit-add-tab]').first().click()
  await page.locator('[data-sidebar-right-guide-entry="sidechat"]').click()
  // The host focuses the shared page; no second thread and no second tab.
  await expect(tabs).toHaveCount(initial)
  expect(sidechat()).toBe(1)
})

test('sidechat multi-instance: both plus buttons preserve independent tabs across reload', async ({ page }) => {
  await setSidechatTabs('multiple')
  const sidechat = await stubSidechat(page)
  await page.goto(PAGE_URL, { waitUntil: 'domcontentloaded' })
  await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached({ timeout: 90_000 })
  await dismissOnboarding(page)
  await sendFirstMessage(page)
  await page.locator('[data-sidebar-right-expand]').first().click()
  await page.locator('[data-sidebar-right-guide-entry="sidechat"]').click()
  await expect.poll(() => sidechat()).toBe(1)
  const threadSelector = page.locator('[data-bsb-sidechat]:visible select')
  await expect(threadSelector).toHaveValue('test-thread-1')
  const tabs = page.locator('[data-sidebar-right-panel] [role="tab"]')
  const initial = await tabs.count()
  await page.locator('[data-dockkit-add-tab]').first().click()
  await page.locator('[data-sidebar-right-guide-entry="sidechat"]').click()
  await expect.poll(() => sidechat()).toBe(2)
  await expect(tabs).toHaveCount(initial + 1)
  await expect(threadSelector).toHaveValue('test-thread-2')
  await page.locator('[data-dsh-native-tab-host]:visible button[aria-label="新建对话"], [data-dsh-native-tab-host]:visible button[aria-label="New thread"]').click()
  await expect.poll(() => sidechat()).toBe(3)
  await expect(tabs).toHaveCount(initial + 2)
  await expect(threadSelector).toHaveValue('test-thread-3')
  const saved = await page.evaluate(() => JSON.parse(localStorage.getItem('dsh-sidebar:v1:native-sidechat-bindings') ?? '[]') as Array<{ threadId: string }>)
  expect(saved.map(row => row.threadId).sort()).toEqual(['test-thread-1', 'test-thread-2', 'test-thread-3'])
  await page.reload({ waitUntil: 'domcontentloaded' })
  await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached({ timeout: 90_000 })
  await expect(tabs).toHaveCount(initial + 2, { timeout: 30_000 })
  const restored = new Set<string>()
  for (const index of await tabs.all()) {
    await index.click()
    if (await threadSelector.isVisible()) restored.add(await threadSelector.inputValue())
  }
  expect([...restored].sort()).toEqual(['test-thread-1', 'test-thread-2', 'test-thread-3'])
  expect(sidechat(), 'reload must not create replacement threads').toBe(3)
  await setSidechatTabs('single')
})

test('plugin mounts into the DSH shell and survives a built-in tab sweep', async ({ page }) => {
  const pageErrors: string[] = []
  const consoleErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(String(error)))
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push(message.text())
  })

  // Load the shell. The app renders into #root; the plugin appends its own
  // [data-dsh-better-sidebar] host once its client half activates.
  //
  // The editor chunk (client-editor.js) loads as soon as ANY files-window tab
  // renders — the seeded home tab mounts the moment the panel expands, long
  // before the tree click below — so the response wait must be armed BEFORE
  // goto, or it misses the fetch and times out.
  const editorChunk = page.waitForResponse(
    (response) => response.url().includes('/sidebar/bundle/editor.js'),
    { timeout: 120_000 },
  )
  await page.goto(PAGE_URL, { waitUntil: 'domcontentloaded' })
  await expect(page.locator('#root > *')).not.toHaveCount(0, { timeout: 90_000 })
  const sidebar = page.locator('[data-dsh-better-sidebar]')
  await expect(sidebar).toBeAttached({ timeout: 90_000 })
  // The unified panel host: the fixed containing block every panel lives in
  // (data-dsh-panel-host). Its presence is part of the injection contract.
  await expect(page.locator('[data-dsh-panel-host]')).toBeAttached({ timeout: 90_000 })
  // The host's global z-index is part of the layering contract: it must
  // sit above the AppFrame overlay layer (20) and below DSH's ui-cordis
  // dynamic-plugin panel (fixed, 30) so that surface is never hidden behind
  // the workbench, and below the DSH float stack (100+).
  const hostZ = await page.locator('[data-dsh-panel-host]').evaluate(
    (el) => Number.parseFloat(getComputedStyle(el).zIndex),
  )
  expect(hostZ).toBeGreaterThan(20)
  expect(hostZ).toBeLessThan(30)

  // A keyless boot stacks onboarding takeovers that mask the whole shell; see
  // dismissOnboarding.
  await dismissOnboarding(page)

  // The seeded session must give the sidebar a session scope: without it the
  // workbench has no pane to render and the tab sweep is impossible.
  const tabBar = sidebar.locator('[title]')
  await expect(tabBar.first()).toBeAttached({ timeout: 90_000 })

  // Regression: with the panels still COLLAPSED, the document must not grow
  // beyond the viewport. Collapsed panels are slid off-screen with
  // `transform: translate(102%)`, and a transformed element still
  // contributes to its ancestors' scrollable overflow — unclipped, the
  // hidden panels extended the document's scroll area and the whole page
  // became draggable left-right and up-down. The panel host clips at the
  // viewport edge (overflow: hidden), so scrollWidth/scrollHeight must stay
  // within the viewport here. (Assert <= not == : a classic scrollbar
  // narrows clientWidth, so scrollWidth may sit slightly under innerWidth.)
  await expect
    .poll(
      () =>
        page.evaluate(() => ({
          overflowX: document.documentElement.scrollWidth <= window.innerWidth,
          overflowY: document.documentElement.scrollHeight <= window.innerHeight,
        })),
      { timeout: 30_000 },
    )
    .toEqual({ overflowX: true, overflowY: true })

  // Crash-marker assertions shared by every step.
  const assertNoCrash = async (): Promise<void> => {
    await expect
      .poll(async () => pageErrors, { timeout: 5_000 })
      .toEqual([])
    // Fail with the actual strip text so a regression is diagnosable from
    // the test report alone (a strip renders the client fail() message).
    const stripTexts = await sidebar.locator('div').evaluateAll(
      (nodes, patterns) => nodes.filter((node) => {
        const text = (node.textContent ?? '').trim()
        return patterns.some((pattern) => pattern.test(text))
      }).map((node) => (node.textContent ?? '').trim()),
      CRASH_STRIP_PATTERNS,
    )
    expect(stripTexts, 'a dsh-better-sidebar error strip is present in the sidebar').toEqual([])
  }

  // The native Sidebar's way in lives in the conversation header's corner,
  // which DSH renders only for a session with content — the seeded session
  // starts blank, so give it one message first.
  await sendFirstMessage(page)

  // The plugin's own surface is the bottom workbench: its expand/collapse
  // control is registered into DSH's session-header utilities (the header's
  // corner belongs to the native sidebar), and the workbench host itself is
  // mounted. Both are stable addressing surfaces for user CSS / presets.
  // 宿主会为每个保留会话渲染隐藏的会话头副本（rect 仍在）——入口断言看**可见**的那个，
  // 而不是统计 attached 节点数。
  await expect(page.locator('[data-dsh-bottom-toggle]:visible').first()).toBeAttached({ timeout: 30_000 })
  await expect(page.locator('[data-dsh-bottom-panel]')).toBeAttached()

  // DSH 0.1.5 owns the right column: the plugin contributes tab TYPES to the
  // host's native right Sidebar instead of drawing its own panel. Open it
  // through the host's own control (the conversation header's corner) and
  // drive the plugin's content from the guide page the surface seeds.
  const pane = page.locator('[data-sidebar-right-panel]')
  const addTab = page.locator('[data-dockkit-add-tab]').first()
  await page.locator('[data-sidebar-right-expand]').first().click()
  await expect(pane).toBeVisible({ timeout: 30_000 })
  await expect(
    page.locator('[data-sidebar-right-guide]'),
    'a freshly expanded surface shows the guide page',
  ).toBeVisible({ timeout: 30_000 })

  // The start page is the PLUGIN's chain takeover, not the host's shipped
  // guide: the marker exists only on the plugin's grid, and its column count
  // follows the measured pane width (two columns from 520px on).
  const startPage = page.locator('[data-dsh-guide-grid]')
  await expect(startPage, 'the plugin start-page takeover must own the guide body').toBeVisible({ timeout: 30_000 })
  const startPageGeometry = await startPage.evaluate((element) => ({
    width: element.clientWidth,
    columns: element.getAttribute('data-guide-columns'),
    align: element.getAttribute('data-guide-align'),
  }))
  expect(startPageGeometry.columns).toBe(startPageGeometry.width >= 520 ? '2' : '1')
  expect(startPageGeometry.align).toBe('center')
  // The host's terminal card keeps its native shell menu under the takeover.
  await expect(
    page.locator('[data-sidebar-right-guide-entry="terminal"] [data-guide-shell-menu]'),
    'the terminal card must expose the host shell menu',
  ).toHaveCount(1, { timeout: 30_000 })

  // Every built-in descriptor must be registered as a native tab type: the
  // guide lists one entry per type, so a missing entry is a real regression
  // (descriptor removed, registration failed, or the type got disabled).
  for (const kind of NATIVE_TABS) {
    await expect(
      page.locator(`[data-sidebar-right-guide-entry="${kind}"]`),
      `the plugin's native tab type "${kind}" is not offered by the guide`,
    ).toHaveCount(1)
  }

  // The browser kind the plugin handed to the host is NOT offered on a web
  // profile: DSH 0.1.7 mounts its browser package only for the desktop
  // profile. Pinned rather than merely omitted, so a future lane that starts
  // seeing a browser entry learns the host changed its mind.
  await expect(
    page.locator('[data-sidebar-right-guide-entry="browser"]'),
    'the web profile must not offer a browser guide entry at DSH 0.1.7',
  ).toHaveCount(0)

  // Compare real boxes with the official compass title: jsdom cannot catch
  // a nested inline SVG's baseline offset or the host gap plus our margin.
  const chipGeometry = (node: Element) => {
    const svg = node.querySelector('svg')!
    const icon = svg.getBoundingClientRect()
    const row = node.getBoundingClientRect()
    const walker = document.createTreeWalker(node, NodeFilter.SHOW_TEXT)
    let text: Node | null
    while ((text = walker.nextNode()) !== null) {
      if (text.textContent?.trim() && !svg.contains(text)) break
    }
    if (text === null) throw new Error('tab title text is missing')
    const range = document.createRange()
    range.selectNodeContents(text)
    return {
      width: icon.width,
      height: icon.height,
      gap: range.getBoundingClientRect().left - icon.right,
      offset: icon.top + icon.height / 2 - (row.top + row.height / 2),
    }
  }
  const activeChipTitle = pane.locator('[data-dockkit-tab][aria-selected="true"] [data-dockkit-tab-title]').first()
  const officialGeometry = await activeChipTitle.evaluate(chipGeometry)

  // Sweep every type through the guide. Each open mounts a viewer, where a
  // failure appears as a pageerror or a crash strip that the next assertion sees. A pane
  // holds one guide tab, so re-seed it through the strip's add control before
  // every pick.
  for (const kind of NATIVE_TABS) {
    if (await page.locator('[data-sidebar-right-guide]').count() === 0) await addTab.click()
    const entry = page.locator(`[data-sidebar-right-guide-entry="${kind}"]`)
    await expect(entry, `guide entry "${kind}" must be reachable`).toHaveCount(1, { timeout: 30_000 })
    let changesRequests = 0
    /** Count the session-event requests the browser actually issues while idle. */
    const countChangesRequest = (request: { url(): string }): void => {
      if (request.url().includes('/sidebar/api/changes.ops')) changesRequests += 1
    }
    if (kind === 'git') page.on('request', countChangesRequest)
    await entry.click()
    if (kind === 'git') {
      await page.locator('[data-dsh-native-tab-host]:visible').getByRole('tab', { name: /^(Session|本轮文件)$/ }).click()
      await page.waitForTimeout(8_000)
      page.off('request', countChangesRequest)
      expect(changesRequests, '空窗 8 秒内应有一次基线请求和一条等待中的增量请求').toBe(2)
    }
    await page.waitForTimeout(1_500)
    await assertNoCrash()
    if (kind === 'files' || kind === 'git') {
      const geometry = await activeChipTitle.evaluate(chipGeometry)
      expect(geometry.width).toBe(officialGeometry.width)
      expect(geometry.height).toBe(officialGeometry.height)
      expect(Math.abs(geometry.gap - officialGeometry.gap), `${kind} icon/title spacing`).toBeLessThan(0.5)
      expect(Math.abs(geometry.offset - officialGeometry.offset), `${kind} icon vertical centring`).toBeLessThan(0.5)
    }
  }

  if (await page.locator('[data-sidebar-right-guide]').count() === 0) await addTab.click()
  await page.locator('[data-sidebar-right-guide-entry="sidechat"]').click()
  await expect(page.locator('[data-bsb-sidechat] [data-composer-input]:visible')).toHaveCount(1, { timeout: 30_000 })

  // The native tab body host is a BLOCK scroller with a definite height, not a
  // flex container, so a tab root that only declares `flex: 1` collapses to its
  // content height — exactly how the side-chat composer used to drift away from
  // the pane bottom. The native adapter wraps every body in a full-height column
  // host; assert the box really fills its pane and the composer sits on the
  // pane's floor. This is the regression guard for that fill contract.
  await expect
    .poll(
      () => page.evaluate(() => {
        const hosts = [...document.querySelectorAll('[data-dsh-native-tab-host]')]
        const host = hosts.find(element => element.getBoundingClientRect().height > 0)
        if (host === undefined) return 'no visible native tab host'
        // The wrapper's parent is the SLOT HOST, which renders with
        // `display: contents` and therefore has no box of its own; the pane
        // body is the first ancestor that actually draws one.
        const view = host.ownerDocument.defaultView
        let paneBody = host.parentElement
        while (paneBody !== null && (view?.getComputedStyle(paneBody).display ?? '') === 'contents') {
          paneBody = paneBody.parentElement
        }
        if (paneBody === null) return 'the native tab host has no boxed ancestor'
        const fillGap = Math.round(paneBody.getBoundingClientRect().height - host.getBoundingClientRect().height)
        if (Math.abs(fillGap) > 2) return `tab body does not fill its pane: gap ${fillGap}px`
        const composer = document.querySelector('[data-bsb-sidechat] [data-composer-input]')
        if (composer === null) return 'the side-chat composer is not rendered'
        return 'filled'
      }),
      { timeout: 30_000 },
    )
    .toBe('filled')

  // DSH 0.1.5-rc.1+ renders a guide entry's `description` line only while
  // the guide lists at most 4 entries (`MAX_DESCRIBED_ENTRIES` in the host's
  // GuideBody) — a longer list drops every description and shows titles
  // alone. Shrink the enabled set through the plugin's OWN settings route
  // (scratch-profile prefs only, never the user's) so three types stay
  // enabled (files / sidechat / browser), then require the Files capsule to
  // really grow its description line. This is the host-side proof of the
  // rc.1 description restore: before it every entry was a title-only
  // capsule, so no entry count could ever surface the text.
  const settingsGet = await api.post(sidebarApi('settings.get'), { data: {} })
  expect(settingsGet.ok(), `settings.get: ${settingsGet.status()}`).toBe(true)
  const settingsGetBody = (await settingsGet.json()) as { value?: { tabsEnabled?: Record<string, boolean> } }
  const originalTabsEnabled = settingsGetBody.value?.tabsEnabled ?? {}
  /** The types this check switches off (leaving three entries, i.e. ≤4). */
  const shrunken = ['git', 'subagent'] as const
  try {
    // Send the FULL map back (the route's patch is key-wise merged, so a
    // full map is correct whether the host merges or replaces).
    const tabsEnabled: Record<string, boolean> = { ...originalTabsEnabled }
    for (const id of shrunken) tabsEnabled[id] = false
    const tabsUpdate = await api.post(sidebarApi('settings.update'), { data: { patch: { tabsEnabled } } })
    expect(tabsUpdate.ok(), `settings.update (tabsEnabled): ${tabsUpdate.status()} ${await tabsUpdate.text()}`).toBe(true)
    // Re-seed the guide (a pane holds one guide tab) and wait for the
    // shrunken list: the three remaining entries render their descriptions.
    if (await page.locator('[data-sidebar-right-guide]').count() === 0) await addTab.click()
    const filesCapsule = page.locator('[data-sidebar-right-guide-entry="files"]')
    await expect(filesCapsule, 'the Files entry must still be offered after the shrink').toHaveCount(1, { timeout: 30_000 })
    await expect(
      filesCapsule,
      'with ≤4 guide entries the Files capsule must render its description line',
    ).toContainText('workspace tree', { timeout: 30_000 })
    for (const disabled of shrunken) {
      await expect(
        page.locator(`[data-sidebar-right-guide-entry="${disabled}"]`),
        `the disabled "${disabled}" type must leave the guide`,
      ).toHaveCount(0)
    }
  } finally {
    // Restore the profile's original prefs even on failure. The patch merges
    // key-wise, so sending the original map back is NOT enough — the three
    // `false` entries written above would survive. Every key this check
    // touched is restored explicitly (an absent key means enabled, so a key
    // the profile never set goes back to `true`). This lane's later tests
    // (perf.e2e.ts) sweep the guide and would otherwise find types missing.
    const restored: Record<string, boolean> = { ...originalTabsEnabled }
    for (const id of shrunken) restored[id] = originalTabsEnabled[id] ?? true
    const restore = await api.post(sidebarApi('settings.update'), { data: { patch: { tabsEnabled: restored } } })
    expect(restore.ok(), `settings.update (restore tabsEnabled): ${restore.status()} ${await restore.text()}`).toBe(true)
  }

  // Create and release a side thread on the real host.
  const start = await api.post(sidebarApi('sidechat.start'), {
    data: { sessionId: seededSessionId },
  })
  expect(start.ok(), `sidechat.start: ${start.status()} ${await start.text()}`).toBe(true)
  const startBody = (await start.json()) as { ok: boolean; value?: { childId?: string }; error?: { code?: string; message?: string } }
  expect(startBody.ok, `sidechat.start envelope: ${JSON.stringify(startBody)}`).toBe(true)
  const childId = startBody.value?.childId
  expect(childId, 'sidechat.start must return a child session id').toMatch(/^session-/)
  const list = await hostRpc<{ items: Array<{ sessionId: string }> }>(api, 'session.list', {})
  expect(
    list.value.items.some(item => item.sessionId === childId),
    'the thread child must appear in the host session list',
  ).toBe(true)
  const dispose = await api.post(sidebarApi('sidechat.dispose'), { data: { childId } })
  expect(dispose.ok(), `sidechat.dispose: ${dispose.status()}`).toBe(true)
  const coldList = await hostRpc<{ items: Array<{ sessionId: string }> }>(api, 'session.list', {})
  expect(coldList.value.items.some(item => item.sessionId === childId)).toBe(true)

  // The editor chunk (client-editor.js) only loads when the plugin's files
  // window renders. The plugin took the built-in `files` kind over, so the
  // guide's Files entry IS the plugin's explorer: open it and click the seeded
  // file in its tree — the highest-risk surface (CodeMirror chunk + fs routes).
  if (await page.locator('[data-sidebar-right-guide]').count() === 0) await addTab.click()
  await page.locator('[data-sidebar-right-guide-entry="files"]').click()
  const fileRow = pane.locator(`[role="button"][title$="${SEEDED_FILE}"]:visible`)
  await expect(fileRow, `the seeded "${SEEDED_FILE}" file must appear in the plugin's explorer`).toHaveCount(1, { timeout: 30_000 })
  // Click near the row's LEFT edge: hovering reveals an @-reference button at
  // the row's right end, and a center click on a narrow dock lands on it
  // (referencing the file into the composer instead of opening it).
  await fileRow.click({ position: { x: 8, y: 8 } })
  await editorChunk
  await expect(
    pane.locator('.cm-editor').first(),
    'the plugin editor must render the seeded file inside the native tab',
  ).toBeVisible({ timeout: 30_000 })
  // Find-in-file (Cmd/Ctrl+F): the plain-text tab is a code viewer with no
  // edit toggle — the editor is mounted in its "preview" (read-mostly)
  // surface, which must search too. The extension rides the SHARED base
  // extension list, so this proves the search panel opens in a real browser
  // against the lazily-loaded editor chunk (the jsdom spec covers the unit
  // level). Mod is Cmd on macOS, Ctrl everywhere else.
  await pane.locator('.cm-content:visible').first().click()
  await page.keyboard.press(`${process.platform === 'darwin' ? 'Meta' : 'Control'}+f`)
  const searchPanel = pane.locator('.cm-panels-top .cm-search')
  await expect(
    searchPanel,
    'Cmd/Ctrl+F must open the top-pinned search panel in the code viewer',
  ).toHaveCount(1, { timeout: 10_000 })
  await page.keyboard.press('Escape')
  await expect(searchPanel, 'Escape must close the search panel').toHaveCount(0, { timeout: 10_000 })
  await page.waitForTimeout(1_500)
  await assertNoCrash()

  // The packed Docking-only profile opens Markdown source through the Code fallback.
  await pane.getByRole('tab', { name: /Files|文件/ }).first().click()
  const mdRow = pane.locator(`[role="button"][title$="${SEEDED_MD_FILE}"]:visible`)
  await expect(mdRow, `the seeded "${SEEDED_MD_FILE}" file must appear in the plugin's explorer`).toHaveCount(1, { timeout: 30_000 })
  await mdRow.click({ position: { x: 8, y: 8 } })
  const diagramEditor = pane.locator('.cm-content[contenteditable="true"]:visible')
  const tailLine = diagramEditor.locator('.cm-line').filter({ hasText: 'tail text' })
  await expect(
    tailLine,
    'the Code fallback displays the Markdown source',
  ).toBeVisible({ timeout: 30_000 })
  await assertNoCrash()

  // Selection references commit as CHIPS, not quoted blocks: select a line in
  // the Markdown editor, click the floating "add to conversation" button, and
  // require the composer to hold one reference chip whose label is
  // `path:lines` — with no fenced body anywhere in the draft. This is the
  // whole point of the chip path: a host that ignores the reference-insert
  // event degrades to plain text and fails right here.
  // Seed the draft with a word that does NOT end in whitespace: the host's
  // chip insert only adds a space after the chip, so without the plugin's own
  // leading separator the chip would read `hello` + chip with no gap.
  const composer = composerEditable(page)
  await composer.click()
  await page.keyboard.type('hello')
  await tailLine.click()
  await page.keyboard.press('End')
  await page.keyboard.press('Shift+Home')
  const addToChat = page.locator('button', { hasText: /添加到对话|Add to conversation/ }).first()
  await expect(addToChat, 'selecting Markdown source text must raise the add-to-conversation button')
    .toBeVisible({ timeout: 10_000 })
  await addToChat.click()
  // `data-composer-chip` is the host's own anchor for a composer chip (its
  // JSDoc names e2e as the reason it exists) — a bare `[class*="reference"]`
  // match could land on any element whose hashed class happens to contain it.
  //
  // The chip's VISIBLE label is the localized `quoteChip` string ("引用 …" /
  // "Quote …") carrying the file name and line range; the compact `path:line`
  // form is the chip's clipboard text, not its face (#1111). Match the file
  // name, not the separator, and require exactly one chip so a duplicated
  // insert still fails.
  const chip = page.locator('[data-composer-chip]').filter({ hasText: SEEDED_MD_FILE })
  await expect(chip, 'the selection must land in the composer as a reference chip')
    .toHaveCount(1, { timeout: 10_000 })
  // A selection chip's `ref` is a fenced block, not a path: the host must not
  // mark it openable, or a click would hand that block to the file opener.
  await expect(chip, 'a selection chip must not advertise itself as openable')
    .not.toHaveClass(/openable/u)
  const composerText = await composer.innerText()
  expect(composerText, 'the draft must not carry the quoted body the chip replaced')
    .not.toContain('```')
  // The chip must not fuse with the word typed before it. The exact separator
  // is the composer's business (Lexical may render it as a line break rather
  // than a space), so assert the boundary, not the character.
  expect(composerText, 'the chip must not stick to the word typed before it')
    .toMatch(/hello\s/u)
  await assertNoCrash()

  // The plugin's own console prefix must never appear in errors, and no
  // unhandled rejection may escape the sweep.
  const pluginErrors = consoleErrors.filter((text) => /dsh-better-sidebar|Unhandled/.test(text))
  expect(pluginErrors, 'plugin-prefixed or unhandled console errors during the sweep').toEqual([])
  expect(pageErrors, 'pageerrors during the sweep').toEqual([])

  // Final screenshot: the rendered panel with a session is the lane's proof.
  await page.screenshot({ path: 'test-results/mount-final.png' })
})

test('the workbench Code fallback saves Markdown source', { tag: '@mount-smoke' }, async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', error => pageErrors.push(String(error)))
  await gotoPage(page)
  await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached()
  await dismissOnboarding(page)

  const toggle = page.locator('[data-dsh-panel-toggle="right"]:visible').first()
  await expect(toggle).toBeVisible()
  if (await toggle.getAttribute('aria-pressed') !== 'true') await toggle.click()
  const pane = page.locator('[data-dsh-panel="right"]:visible')
  await expect(pane).toBeVisible()

  // The Code fallback edits Markdown and preserves the file’s original line endings.
  await pane.getByRole('button', { name: /^(Files|文件)$/ }).click()
  await pane.locator(`[role="button"][title$="${SEEDED_README_FILE}"]:visible`).click({ position: { x: 8, y: 8 } })
  const readmeEditor = pane.locator('.cm-content[contenteditable="true"]:visible')
  await expect(readmeEditor.getByText('# Readme Style', { exact: true })).toBeVisible({ timeout: 30_000 })
  await expect(readmeEditor.getByText('**Fixture bold**', { exact: true })).toBeVisible()
  await expect(pane.getByRole('button', { name: /^(Raw|原文|Render|渲染)$/ })).toHaveCount(0)
  const editedLine = readmeEditor.getByText(/^Editable marker\./)
  await editedLine.click()
  await page.keyboard.press('End')
  await page.keyboard.insertText(' saved')
  await expect(editedLine).toHaveText('Editable marker. saved')
  const seededReadme = join(WORKSPACE_PATH, SEEDED_README_FILE)
  expect(readFileSync(seededReadme, 'utf8')).toBe(SEEDED_README_SOURCE)
  await pane.getByRole('button', { name: /^(Save|保存)$/ }).click()
  await expect.poll(() => readFileSync(seededReadme, 'utf8')).toBe(
    SEEDED_README_SOURCE.replace('Editable marker.', 'Editable marker. saved'),
  )
  expect(pageErrors).toEqual([])
})

test('the bottom workbench opens the plugin terminal (#774) without shadowing the host terminal', async ({ page }) => {
  // The bottom terminal is the ONE plugin page that is not a native tab type
  // (`bottomOnly`): it draws its own xterm against the host's session-scoped
  // terminal service. Two things must hold at once in a real browser —
  //  - the tab opens, mounts a real emulator and the chunk is fetched from
  //    /sidebar/bundle/terminal.js, with no console error or pageerror, and
  //  - DSH's own right-Sidebar `terminal` capsule is STILL exactly one: the
  //    plugin must not be shadowing the host again (AGENTS §2).
  const pageErrors: string[] = []
  const consoleErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(String(error)))
  page.on('console', (message) => {
    if (message.type() === 'error') consoleErrors.push(message.text())
  })

  const terminalChunk = page.waitForResponse(
    (response) => response.url().includes('/sidebar/bundle/terminal.js'),
    { timeout: 120_000 },
  )
  await page.goto(PAGE_URL, { waitUntil: 'domcontentloaded' })
  await expect(page.locator('#root > *')).not.toHaveCount(0, { timeout: 90_000 })
  const sidebar = page.locator('[data-dsh-better-sidebar]')
  await expect(sidebar).toBeAttached({ timeout: 90_000 })
  await dismissOnboarding(page)

  // The seeded session already has content — the header's workbench toggle is
  // registered into DSH's session-header utilities, which render only for such
  // a session. Open the native right column FIRST: the guide below is what the
  // shadowing assertion reads, and the bottom panel anchors itself to the
  // center column DSH's AppFrame lays out between the two sidebars, so the
  // column has to be in its settled geometry before the panel measures it.
  await sendFirstMessage(page)
  await page.locator('[data-sidebar-right-expand]').first().click()
  const guide = page.locator('[data-sidebar-right-guide]')
  await expect(guide).toBeVisible({ timeout: 60_000 })
  const hostTerminalEntry = page.locator('[data-sidebar-right-guide-entry="terminal"]')
  await expect(
    hostTerminalEntry,
    'the host terminal capsule must exist before the plugin one (baseline)',
  ).toHaveCount(1, { timeout: 30_000 })

  // The workbench toggle is a TOGGLE, and a session that already shows its
  // seeded editor tab is open on arrival — clicking unconditionally would
  // collapse it, and every later query would then measure the slid-off
  // (translateY(102%)) panel.
  //
  // It is also HIDDEN while the host right sidebar is open (the plugin's own
  // rule: that corner belongs to the host's Split/Fullscreen/Collapse cluster),
  // so the sidebar opened above must be collapsed again before the toggle can
  // be clicked at all. Waiting for it while the panel is open was a race the
  // suite used to win by landing inside the 500 ms re-check window — and lost
  // on 2026-10-15 (identical commit, one run green and one red).
  await page.locator('[data-sidebar-right-toggle]').first().click()
  await expect(
    page.locator('[data-sidebar-right-expand]').first(),
    'the right sidebar must be collapsed before the workbench toggle can render',
  ).toBeVisible({ timeout: 30_000 })
  const bottomExpand = page.locator('[data-dsh-bottom-toggle]:visible').first()
  await expect(bottomExpand).toBeAttached({ timeout: 60_000 })
  if ((await bottomExpand.getAttribute('data-active')) !== 'true') await bottomExpand.click()
  await expect(bottomExpand, 'the workbench must end up expanded').toHaveAttribute('data-active', 'true', { timeout: 30_000 })
  // The layout push is the expanded state's own observable: it is 0 while the
  // workbench is closed (`bottomPushHeight`), so this also proves the panel is
  // on screen rather than mid-slide.
  await expect
    .poll(
      () => page.evaluate(() => Number.parseFloat(
        document.documentElement.style.getPropertyValue('--dsh-sidebar-bottom'),
      ) || 0),
      { timeout: 60_000 },
    )
    .toBeGreaterThan(0)
  const bottomPanel = page.locator('[data-dsh-bottom-panel]')
  await expect(bottomPanel).toBeVisible({ timeout: 30_000 })

  // The workbench's NEW-TAB surface is what must offer the type. An empty pane
  // renders one card per openable type (`PaneEmptyCards`), fed by the very
  // same `buildNewTabOptions` list as the + menu — so a `Terminal` card here
  // is the same registration evidence, and unlike the + button it cannot be
  // pushed out of the viewport by the strip's own scrollport.
  const terminalCard = bottomPanel.getByRole('button', { name: 'Terminal', exact: true })
  await expect(
    terminalCard,
    'the bottom workbench must offer the plugin terminal as an openable type',
  ).toHaveCount(1, { timeout: 30_000 })
  await terminalCard.click()

  const terminal = bottomPanel.locator('[data-dsh-bottom-terminal]')
  await expect(terminal, 'the bottom terminal view must mount').toHaveCount(1, { timeout: 30_000 })
  await expect(
    terminal.locator('.xterm'),
    'a real xterm emulator must be attached (the chunk materialized)',
  ).toHaveCount(1, { timeout: 60_000 })
  await terminalChunk
  // The host service is mounted on the web profile, so the view leaves its
  // pending phases; a PTY the sandbox refuses still ends in a terminal state
  // (failed/disconnected), which the status line reports rather than crashes.
  await expect
    .poll(async () => terminal.getAttribute('data-terminal-state'), { timeout: 60_000 })
    .not.toBe('unavailable')
  expect(
    await terminal.getAttribute('data-terminal-state'),
    'the terminal must not wedge in a pending phase',
  ).not.toBe('loading')

  // Shadowing check: the plugin's entry is bottom-only, so the host's own
  // guide STILL lists exactly one `terminal` capsule — with the plugin's
  // terminal now open beside it — and never one for `terminal-bottom`.
  // The sidebar was collapsed to reach the workbench toggle above, so it is
  // re-opened here: this check IS about the host's guide being intact.
  await page.locator('[data-sidebar-right-expand]').first().click()
  await expect(guide).toBeVisible({ timeout: 30_000 })
  await expect(
    hostTerminalEntry,
    'the plugin must not shadow the host terminal',
  ).toHaveCount(1, { timeout: 30_000 })
  await expect(
    page.locator('[data-sidebar-right-guide-entry="terminal-bottom"]'),
    'a bottom-only type must never take a guide slot',
  ).toHaveCount(0)
  await expect(guide).toBeVisible()

  expect(pageErrors, 'pageerrors during the terminal open').toEqual([])
  expect(
    consoleErrors.filter((text) => /dsh-better-sidebar|Unhandled/.test(text)),
    'plugin-prefixed or unhandled console errors during the terminal open',
  ).toEqual([])
  await page.screenshot({ path: 'test-results/mount-terminal.png' })
})

test('a shell-stamped render URL mounts normally; plugin chrome carries the stable data attributes', async ({ page }) => {
  // The official DSH Desktop shell stamps every render URL with
  // dsh-desktop-mode / dsh-desktop-platform. Those stamps used to drive the
  // title-bar strip mechanism, which is GONE (the plugin paints no top chrome
  // and no rule ever read the strip it published): the stamps are now inert
  // environment reports, and this scenario pins exactly that — a stamped page
  // mounts the plugin untouched.
  await gotoPage(page, { 'dsh-desktop-mode': 'advanced', 'dsh-desktop-platform': 'win32' })
  await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached({ timeout: 90_000 })
  await expect(
    page.locator('body[data-dsh-title-bar-compat]'),
    'nothing may write the retired title-bar attributes any more',
  ).toHaveCount(0)
  await expect
    .poll(() => page.evaluate(() => document.documentElement.style.getPropertyValue('--dsh-title-bar-strip')))
    .toBe('')
  // The stable addressing surface for custom CSS is mounted: the plugin's own
  // host (its bottom workbench and the header toggle live in DSH's session
  // header, which this stamp-only page has no session for — the
  // native-surface sweep asserts those once a session exists).
  await expect(page.locator('[data-dsh-panel-host]')).toBeAttached()
  // The plugin's interactive chrome opts out of Electron drag regions
  // (issues #103/#111) — inert in plain browsers, present in the bundle
  // (the bundler minifies the property's whitespace, so match loosely).
  const hasNoDragRule = await page.evaluate(() => {
    for (const tag of document.querySelectorAll('style')) {
      if (tag.textContent !== null && /-webkit-app-region:\s*no-drag/.test(tag.textContent)) return true
    }
    return false
  })
  expect(hasNoDragRule, 'the bundle must ship the drag-region opt-out rule').toBe(true)
  // The plugin host is a direct body child, so on macOS it picks up the
  // shell's blanket `body > :not(#root) { no-drag }` and — because app-region
  // ignores pointer-events — the viewport-sized layer inside it cancelled every
  // window-drag strip beneath it (issue #772). A text match only proves the
  // declaration shipped, so this probe reproduces the SHELL's two darwin rules
  // verbatim, flips the platform attribute the shell stamps, and reads the
  // COMPUTED property. Two things to know when reading the expectations below:
  // the strip itself computes `drag` in every configuration (a fix validated
  // against the strip alone proves nothing), and `[data-dsh-panel-host]` is NOT
  // a body child (it lives inside the host), so its own value is pinned by the
  // unit guard rather than by this probe — see the `layer` expectation.
  const regions = await page.evaluate(() => {
    const style = document.createElement('style')
    style.textContent = [
      'html[data-platform=darwin] [data-window-drag]{-webkit-app-region:drag}',
      'html[data-platform=darwin] body>:not(#root){-webkit-app-region:no-drag}',
    ].join('\n')
    const strip = document.createElement('div')
    strip.setAttribute('data-window-drag', '')
    strip.style.cssText = 'position:fixed;top:0;left:0;right:0;height:8px'
    const probe = document.createElement('div')
    document.head.appendChild(style)
    // INSIDE #root: the shell's real drag strip is a frame child, not a body
    // child — a body child would be caught by the blanket rule itself (it is
    // id-bearing, so it outranks the `[data-window-drag]` rule).
    const root = document.querySelector('#root')
    ;(root ?? document.body).appendChild(strip)
    const host = document.querySelector('[data-dsh-better-sidebar]')
    const layer = document.querySelector('[data-dsh-panel-host]')
    // This stamp-only page has no session, so the panel host has no child of
    // its own; `probe` stands in for the workbench panel the same `> *`
    // selector targets in a real session.
    layer?.appendChild(probe)
    const previous = document.documentElement.dataset.platform
    document.documentElement.dataset.platform = 'darwin'
    const read = (element: Element | null): string => element === null
      ? 'missing'
      : getComputedStyle(element).getPropertyValue('-webkit-app-region').trim()
    const result = { strip: read(strip), host: read(host), layer: read(layer), layerChild: read(probe) }
    probe.remove()
    strip.remove()
    style.remove()
    if (previous === undefined) delete document.documentElement.dataset.platform
    else document.documentElement.dataset.platform = previous
    return result
  })
  expect(regions.strip, 'the drag strip itself must keep computing `drag`').toBe('drag')
  expect(regions.host, 'the plugin host must not take the shell blanket no-drag').toBe('none')
  // NOT discriminating here, and kept as a regression nail only: the layer is
  // not a body child, and this engine does not propagate the property into it,
  // so it reads `none` pre- and post-fix. Its rule is pinned by
  // tests/panel-host-css.spec.ts; in Electron (#772's CDP reading) the layer
  // DOES end up no-drag through that propagation.
  expect(regions.layer, 'the panel layer must keep its own reset').toBe('none')
  expect(regions.layerChild, 'panels stay no-drag so their controls keep receiving clicks').toBe('no-drag')
})

test('the custom-CSS escape hatch injects the user stylesheet live', async ({ page }) => {
  // The one setting the removed scheme row really owned: user-space CSS. It
  // has no scheme gate any more — a non-empty customCss is always applied.
  const update = await api.post(sidebarApi('settings.update'), {
    data: { patch: { customCss: 'html { --dsh-e2e-marker: 1; }' } },
  })
  expect(update.ok(), `settings.update: ${update.status()}`).toBe(true)
  try {
    await page.goto(PAGE_URL, { waitUntil: 'domcontentloaded' })
    await expect(page.locator('[data-dsh-better-sidebar]')).toBeAttached({ timeout: 90_000 })
    await expect(page.locator('style[data-dsh-custom-css="custom"]')).toBeAttached()
    // The injected CSS is live (a custom property the page can read back).
    const marker = await page.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--dsh-e2e-marker').trim())
    expect(marker).toBe('1')
  } finally {
    await api.post(sidebarApi('settings.update'), { data: { patch: { customCss: '' } } })
  }
})

/**
 * The explorer's @-reference button, twice in a row, against a real composer.
 *
 * The shipped regression this pins: the plugin's insert used to rewrite the
 * whole draft through DSH's `setDraft`, whose contract is "replace the whole
 * draft with plain text, removing inline reference chips" — so the second
 * click flattened the first chip into `@dir/file` text (which the host then
 * decorates as `@dir/` plus an undecorated file name, i.e. the "two-piece"
 * mention). A chip-free second insert is what the host's own picker does; the
 * composer must therefore hold exactly two chips and no plain-text reference.
 */
test('the explorer @-reference button keeps earlier chips (no whole-draft rewrite)', async ({ page }) => {
  const pageErrors: string[] = []
  page.on('pageerror', (error) => pageErrors.push(String(error)))

  // One workspace directory for the folder-reference half of this test; it is
  // created before the page loads so the tree's first listing already has it.
  const refDir = 'refs'
  mkdirSync(join(WORKSPACE_PATH, refDir), { recursive: true })

  await gotoPage(page)
  await dismissOnboarding(page)
  // A session with content: the native sidebar's entry point and the composer
  // both need one.
  await sendFirstMessage(page)

  // Chips exist only in the composer, so the marker itself is the anchor
  // (locale-proof, unlike the composer's aria-label).
  const chips = page.locator('[data-composer-chip]')

  // The plugin's explorer, through the host's own right sidebar.
  const pane = page.locator('[data-sidebar-right-panel]')
  await page.locator('[data-sidebar-right-expand]').first().click()
  await expect(pane).toBeVisible({ timeout: 30_000 })
  if (await page.locator('[data-sidebar-right-guide]').count() === 0) {
    await page.locator('[data-dockkit-add-tab]').first().click()
  }
  await page.locator('[data-sidebar-right-guide-entry="files"]').click()

  /** Reveal and click one row's @-reference action (hover-revealed at the row end). */
  const referenceRow = async (file: string): Promise<void> => {
    const row = pane.locator(`[role="button"][title$="${file}"]:visible`)
    await expect(row, `the seeded "${file}" file must appear in the plugin's explorer`).toHaveCount(1, { timeout: 30_000 })
    await row.hover()
    // "@file" (en) / "@文件" (zh) — match the leading trigger instead of a locale.
    await row.getByRole('button', { name: /^@/ }).click({ timeout: 10_000 })
  }

  await referenceRow(SEEDED_FILE)
  await expect(
    chips,
    'the explorer @-reference must reach the composer as one chip',
  ).toHaveCount(1, { timeout: 15_000 })

  await referenceRow(SEEDED_MD_FILE)
  await expect(
    chips,
    'the second @-reference must leave the first chip intact (a whole-draft rewrite would flatten it)',
  ).toHaveCount(2, { timeout: 15_000 })
  await expect(
    chips.first(),
    'the first chip must still carry its own file, not the flattened mention text',
  ).toContainText(SEEDED_FILE, { timeout: 10_000 })
  await expect(
    page.locator('[data-composer-text-ref]'),
    'no mention may degrade into plain decorated text',
  ).toHaveCount(0)

  // The folder branch stays on purpose the host's plain-text insert (its own
  // folder-drill path): one folder reference must land as DSH's decorated
  // `@refs/` token — and it must not disturb the chips.
  const dirRow = pane.locator(`[class*="explorerDir"]:has([class*="explorerName"]:text-is("${refDir}"))`)
  await expect(dirRow, `the seeded "${refDir}" directory must be listed`).toHaveCount(1, { timeout: 30_000 })
  await dirRow.hover()
  await dirRow.getByRole('button', { name: /^@/ }).click({ timeout: 10_000 })
  await expect(
    page.locator('[data-composer-text-ref]'),
    'the folder insert must reach the composer as the host-decorated plain-text token',
  ).toHaveCount(1, { timeout: 15_000 })
  await expect(chips, 'the folder insert must leave both chips intact').toHaveCount(2)

  // Text typed BETWEEN two references must not change how either insert
  // behaves: the next reference still lands as its own chip, and the earlier
  // ones stay chips (the flattened-draft bug used to eat them on any insert).
  const composer = chips.first().locator('xpath=ancestor::*[@contenteditable="true"][1]')
  const typeInComposer = async (text: string): Promise<void> => {
    // DSH 0.2.2 renders a folder mention as an editable text entity
    // (`canInsertTextBefore: true`), so typing where a click happens to land
    // can legitimately split the token. Put the caret at the very END of the
    // composer instead of relying on click position plus `End` (which a chip
    // or an entity can consume).
    await composer.evaluate((element) => {
      const range = document.createRange()
      range.selectNodeContents(element)
      range.collapse(false)
      const selection = window.getSelection()
      selection?.removeAllRanges()
      selection?.addRange(range)
      ;(element as HTMLElement).focus()
    })
    await page.keyboard.type(text)
  }

  await typeInComposer('prose between mentions ')
  await expect(chips, 'typing must not touch the chips').toHaveCount(2)
  await referenceRow(SEEDED_README_FILE)
  await expect(
    chips,
    'a reference inserted after interleaved prose must add its own chip and keep the rest',
  ).toHaveCount(3, { timeout: 15_000 })
  await expect(chips.first(), 'the first chip must still carry its own file').toContainText(SEEDED_FILE)
  await expect(
    page.locator('[data-composer-text-ref]'),
    'the folder token stays the only plain-text reference',
  ).toHaveCount(1)

  // A multi-line selection from the Markdown editor must add its own chip
  // and preserve the references already in the draft.
  const mdRow = pane.locator(`[role="button"][title$="${SEEDED_MD_FILE}"]:visible`)
  await expect(mdRow).toHaveCount(1, { timeout: 30_000 })
  await mdRow.click({ position: { x: 8, y: 8 } }) // open the file (not the @ action)
  const tail = pane.locator('.cm-content[contenteditable="true"]:visible .cm-line').filter({ hasText: /^tail text$/ })
  await expect(tail, 'the seeded Markdown source must remain visible').toBeVisible({ timeout: 30_000 })
  await tail.click()
  await page.keyboard.press('End')
  await page.keyboard.press('Shift+ArrowUp')
  await page.keyboard.press('Shift+ArrowUp')

  const quoteButton = page.getByRole('button', { name: /Add to conversation|添加到对话/ })
  await expect(quoteButton, 'the selection popup must offer the quote').toHaveCount(1, { timeout: 10_000 })
  await quoteButton.click()
  // Since the selection-to-chat rework (#1052) the quote lands as its own
  // reference CHIP — the fenced body is serialized only when the draft is
  // sent — so the chip count grows to four and the three earlier chips stay
  // intact. `buildSelectionInsert` in the unit suite pins the verbatim payload
  // (fences + newlines); the DOM only carries the compact `path:lines` label.
  await expect(
    chips,
    'the multi-line quote must land as its own chip and leave every earlier chip intact',
  ).toHaveCount(4, { timeout: 15_000 })
  await expect(
    chips.last(),
    'the quote chip must carry the file its selection came from',
  ).toContainText(SEEDED_MD_FILE, { timeout: 10_000 })
  await expect(
    page.locator('[data-composer-text-ref]'),
    'the quote must not degrade into decorated plain text',
  ).toHaveCount(1)

  expect(pageErrors, 'no page error while inserting references').toEqual([])
})


test('the Plugins page can serve the shipped detail document image', async ({ page }) => {
  // The Plugins page resolves locale meta.detail through the host's
  // readBundleDetail and then loads each image through this route. Proving
  // the route answers the installed package catches a detail path that only
  // exists in the source tree (or a package.json#files omission) before a
  // user ever opens the page.
  await gotoPage(page)
  const url = new URL('/api/plugin-manager/detail-file', PAGE_URL)
  url.searchParams.set('bundle', 'dsh-better-sidebar')
  url.searchParams.set('document', 'detail/DETAIL.zh.md')
  url.searchParams.set('path', 'overview.zh.svg')
  const response = await page.request.get(url.href)
  expect(response.status(), 'the plugin detail image route').toBe(200)
  expect(response.headers()['content-type'], 'the image media type').toContain('image/svg+xml')
  const body = await response.text()
  expect(body, 'the shipped overview SVG').toContain('<svg')
  expect(body, 'not an empty placeholder').toContain('viewBox')
})
