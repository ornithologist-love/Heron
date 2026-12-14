import { useEffect, useRef, useState, useSyncExternalStore, type MutableRefObject } from 'react'
import { IconChevronsUpDownOutlineRegular, IconEditOutlineRegular, IconPlusOutlineRegular, Menu, Tooltip, type MenuEntry } from '@deepseek-ai/dsh-client-ui-primitives'
import type { Context } from '../context-types.ts'
import { SIDE_LABEL_PREFIX, SIDE_NEW_THREAD_TITLE, sideThreadRows } from '../sidechat-core.ts'
import { api } from './api.ts'
import { SidechatConversationHost, type RetainedSession } from './compat/NativeTabSlotHost.tsx'
import { IconSaveOutline16 } from './icons.tsx'
import { t } from './locales.ts'
import { sidechatTabsModeOf } from './prefs.ts'
import type { BetterSidebarService, TabComponentProps } from './service.ts'
import { allStateLeaves, type SidebarTab } from './state.ts'
import css from './NativeSidechatTab.module.css'

type SidechatRetained = RetainedSession & {
  session?: { rename(title: string): Promise<unknown> }
}

type SidechatSessions = Context['sessions'] & {
  retain(id: string, options: { source: 'sidebarView'; sidechat: true }): SidechatRetained
  fork(options: { sessionId: string }): Promise<string>
}

type WorkspaceNavigation = {
  openSession(id: string): void
  unarchiveSession(id: string): Promise<void>
}

type WorkspaceCatalog = { list: { getSnapshot(): { archivedSessionIds: readonly string[] } } }

const pendingStarts = new WeakMap<BetterSidebarService, Map<string, Promise<string | undefined>>>()

function startThread(service: BetterSidebarService, sessionId: string, tabId: string) {
  let starts = pendingStarts.get(service)
  if (starts === undefined) {
    starts = new Map()
    pendingStarts.set(service, starts)
  }
  const key = JSON.stringify([sessionId, tabId])
  const pending = starts.get(key)
  if (pending !== undefined) return pending

  // The user can switch away and remount the same tab before creation completes.
  const start = api.sidechatStart(sessionId).then(async ({ childId }) => {
    if (service.hasTab?.(tabId, sessionId) !== false) return childId
    await api.sidechatDispose(childId)
    return undefined
  }).finally(() => { starts.delete(key) })
  starts.set(key, start)
  return start
}

export function sidechatThreadIdOf(tab: SidebarTab): string | undefined {
  const meta = tab.meta as { threadId?: unknown } | undefined
  return typeof meta?.threadId === 'string' ? meta.threadId : undefined
}

function threadTitle(title: string, id: string): string {
  return title === SIDE_NEW_THREAD_TITLE
    ? `${t('sideChatUntitled')} · ${id.slice(-6)}`
    : title.startsWith(SIDE_LABEL_PREFIX) ? title.slice(SIDE_LABEL_PREFIX.length) : title
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

function RetainedSidechat({ sessions, threadId, renameRef }: {
  sessions: SidechatSessions
  threadId: string
  renameRef: MutableRefObject<((title: string) => Promise<void>) | undefined>
}) {
  const [reference, setReference] = useState<SidechatRetained>()
  const [error, setError] = useState<string>()
  useEffect(() => {
    try {
      // sidebarView is the Session Controller's registered source for Sidebar views.
      const retained = sessions.retain(threadId, { source: 'sidebarView', sidechat: true })
      renameRef.current = async (title: string) => { await retained.session?.rename(title) }
      // Chat renders history errors and retries against this same binding.
      setReference(retained)
      return () => {
        renameRef.current = undefined
        retained.release()
      }
    } catch (cause) {
      setError(messageOf(cause))
    }
  }, [sessions, threadId, renameRef])

  if (error !== undefined) return <div className={css.error} role="alert">{t('sideChatError', { message: error })}</div>
  return reference === undefined ? null : <SidechatConversationHost reference={reference} />
}

export function NativeSidechatTab({ ctx, store, scope, tab, visible }: TabComponentProps) {
  const { sessionId } = scope
  const service = ctx.get('betterSidebar')!
  const sessions = ctx.sessions as SidechatSessions
  const workspace = ctx.get('uiWorkspace') as unknown as WorkspaceNavigation
  const workspaces = ctx.get('workspaces') as unknown as WorkspaceCatalog
  const threadId = sidechatThreadIdOf(tab)
  const list = useSyncExternalStore(sessions.list.subscribe, sessions.list.getSnapshot)
  const threads = sideThreadRows(list.byId, sessionId)
  const autoCreate = (tab.meta as { autoCreate?: boolean } | undefined)?.autoCreate === true
  const autoAttempted = useRef(false)
  const pending = useRef(false)
  const renameRef = useRef<((title: string) => Promise<void>) | undefined>(undefined)
  const [busy, setBusy] = useState(false)
  const [menuOpen, setMenuOpen] = useState(false)
  const [renaming, setRenaming] = useState<string | null>(null)
  const [error, setError] = useState<string>()
  const summary = threadId === undefined ? undefined : list.byId[threadId]
  const title = summary === undefined ? undefined : threadTitle(summary.displayTitle, summary.id)

  useEffect(() => {
    if (title !== undefined && title !== tab.title) service.updateTab(tab.id, { title }, sessionId)
  }, [service, sessionId, tab.id, tab.title, title])

  async function run(operation: () => Promise<void>): Promise<void> {
    if (pending.current) return
    pending.current = true
    setBusy(true)
    setError(undefined)
    try {
      await operation()
    } catch (cause) {
      setError(messageOf(cause))
    } finally {
      pending.current = false
      setBusy(false)
    }
  }

  function bind(id: string) {
    service.updateTab(tab.id, { meta: { threadId: id } }, sessionId)
  }

  async function createThread(inPlace: boolean) {
    const childId = await startThread(service, sessionId, tab.id)
    if (childId === undefined) return
    if (inPlace || sidechatTabsModeOf(store.getPrefs()) === 'single') bind(childId)
    else service.openTab({ type: 'sidechat', meta: { threadId: childId } }, scope)
  }

  async function selectThread(id: string) {
    // Tabs closed by the legacy renderer may have archived their child Session.
    if (workspaces.list.getSnapshot().archivedSessionIds.includes(id)) {
      await workspace.unarchiveSession(id)
    }
    if (service.hasTab?.(tab.id, sessionId) === false) return
    const state = store.getSessionState(sessionId)
    const alreadyOpen = state !== undefined && allStateLeaves(state).some(leaf =>
      leaf.tabs.some(candidate => candidate.type === 'sidechat' && sidechatThreadIdOf(candidate) === id))
    if (sidechatTabsModeOf(store.getPrefs()) === 'single' && !alreadyOpen) bind(id)
    else service.openTab({ type: 'sidechat', meta: { threadId: id } }, scope)
  }

  useEffect(() => {
    if (!visible || threadId !== undefined || !autoCreate || autoAttempted.current) return
    autoAttempted.current = true
    const catalog = list.projectionsBySession?.[sessionId]?.values.subagentCatalog
    const newest = catalog?.reduce<typeof catalog[number] | undefined>((latest, row) =>
      threads.some(thread => thread.id === row.id) && (latest === undefined || row.createdAt > latest.createdAt) ? row : latest,
    undefined)?.id ?? threads.at(-1)?.id
    const shared = sidechatTabsModeOf(store.getPrefs()) === 'single'
    void run(() => shared && newest !== undefined ? selectThread(newest) : createThread(true))
  })

  const activeLabel = title ?? (threadId !== undefined ? threadTitle(SIDE_NEW_THREAD_TITLE, threadId) : t('sideChatThreads'))
  const threadItems: MenuEntry[] = threads.map(row => ({
    id: row.id,
    label: threadTitle(row.title, row.id),
  }))
  if (threadId !== undefined && !threads.some(row => row.id === threadId)) {
    threadItems.unshift({ id: threadId, label: activeLabel })
  }

  const commitRename = (): void => {
    const clean = (renaming ?? '').replace(/\s+/g, ' ').trim()
    setRenaming(null)
    if (clean === '' || threadId === undefined || renameRef.current === undefined) return
    const stored = clean.startsWith(SIDE_LABEL_PREFIX) ? clean : `${SIDE_LABEL_PREFIX}${clean}`
    const display = clean.startsWith(SIDE_LABEL_PREFIX) ? clean.slice(SIDE_LABEL_PREFIX.length) : clean
    void run(async () => {
      await renameRef.current?.(stored)
      service.updateTab(tab.id, { title: display }, sessionId)
    })
  }

  return (
    <div className={css.root} data-bsb-sidechat="">
      <div className={css.controls}>
        {renaming !== null ? (
          <form className={css.renameForm} onSubmit={(event) => { event.preventDefault(); commitRename() }}>
            <input
              type="text"
              className={css.renameInput}
              value={renaming}
              aria-label={t('rename')}
              autoFocus
              onChange={(event) => { setRenaming(event.target.value) }}
              onKeyDown={(event) => {
                if (event.key === 'Escape') {
                  event.preventDefault()
                  setRenaming(null)
                }
              }}
            />
            <button type="submit" className={css.renameBtn} disabled={renaming.trim() === ''}>{t('save')}</button>
            <button type="button" className={css.renameBtnSecondary} onClick={() => { setRenaming(null) }}>{t('cancel')}</button>
          </form>
        ) : (
          <>
            <Menu
              open={menuOpen}
              onClose={() => { setMenuOpen(false) }}
              items={threadItems}
              selectedId={threadId}
              onSelect={(id) => {
                setMenuOpen(false)
                if (id !== '' && id !== threadId) void run(() => selectThread(id))
              }}
              portal
              compact
              align="start"
              anchor={(
                <button
                  type="button"
                  className={css.threadPicker}
                  aria-label={t('sideChatThreads')}
                  aria-expanded={menuOpen}
                  disabled={busy || threadItems.length === 0}
                  onClick={() => { setMenuOpen(open => !open) }}
                >
                  <span className={css.threadLabel}>{activeLabel}</span>
                  <IconChevronsUpDownOutlineRegular size={12} />
                </button>
              )}
            />
            <span className={css.spacer} />
            <Tooltip label={t('rename')} side="bottom" delayMs={500}>
              <button type="button" className={css.iconBtn} aria-label={t('rename')}
                disabled={busy || threadId === undefined} onClick={() => { setRenaming(activeLabel) }}>
                <IconEditOutlineRegular size={14} />
              </button>
            </Tooltip>
            <Tooltip label={t('sideChatNew')} side="bottom" delayMs={500}>
              <button type="button" className={css.iconBtn} aria-label={t('sideChatNew')} disabled={busy}
                onClick={() => { void run(() => createThread(threadId === undefined)) }}>
                <IconPlusOutlineRegular size={14} />
              </button>
            </Tooltip>
            <Tooltip label={t('sideChatSaveTitle')} side="bottom" delayMs={500}>
              <button type="button" className={css.iconBtn} aria-label={t('sideChatSave')}
                disabled={busy || threadId === undefined} onClick={() => {
                  if (threadId !== undefined) void run(async () => {
                    const id = await sessions.fork({ sessionId: threadId })
                    workspace.openSession(id)
                  })
                }}>
                <IconSaveOutline16 />
              </button>
            </Tooltip>
          </>
        )}
      </div>
      {error !== undefined && <div className={css.error} role="alert">{t('sideChatError', { message: error })}</div>}
      <div className={css.conversation}>
        {threadId !== undefined && <RetainedSidechat key={threadId} sessions={sessions} threadId={threadId} renameRef={renameRef} />}
      </div>
    </div>
  )
}
