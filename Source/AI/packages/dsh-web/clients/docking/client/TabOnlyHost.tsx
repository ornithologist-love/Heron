import { useCallback, useEffect, useMemo, useState, useSyncExternalStore } from 'react'
import type { Context } from '../context-types.ts'
import type { SidebarStore, SidebarTab } from './state.ts'
import { TabContent } from './sidebar/TabContent.tsx'
import { isTabView } from '../../../bridge/view-mode.js'

function query() {
  return new URLSearchParams(window.location.search)
}

function readTab(): SidebarTab {
  const params = query()
  const type = params.get('tabType') || 'editor'
  const path = params.get('path') || undefined
  const url = params.get('url') || undefined
  const title = params.get('title') || type
  const id = params.get('tabId') || `${type}:${path ?? url ?? 'main'}`
  const lineRaw = params.get('line')
  const line = lineRaw && /^\d+$/.test(lineRaw) ? Number(lineRaw) : undefined
  return { id, type, title, path: path ?? url, ...(line === undefined ? {} : { line }) }
}

/** Full-pane host for one docking tab inside the native desktop shell. */
export function TabOnlyHost({ ctx, store }: { ctx: Context; store: SidebarStore }) {
  const tab = useMemo(readTab, [])
  const sessionId = query().get('sessionId') || store.getSnapshot().sessionId
  const [cwd, setCwd] = useState<string | undefined>(store.getSnapshot().cwd)
  const [ready, setReady] = useState(false)
  const localeRevision = useSyncExternalStore(
    useMemo(() => (callback: () => void) => ctx.locale.subscribe(callback), [ctx]),
    useCallback(() => ctx.locale.getSnapshot().active, [ctx]),
  )
  const [tabsVersion, setTabsVersion] = useState(0)
  useEffect(() => {
    const service = ctx.get('betterSidebar')
    if (service === undefined) return
    return service.subscribe(() => setTabsVersion(version => version + 1))
  }, [ctx])

  useEffect(() => {
    if (!isTabView() || sessionId === undefined) return
    let cancelled = false
    const sessions = ctx.sessions as typeof ctx.sessions & { retain?(id: string, options: { source: string }): { ready: Promise<unknown>; release(): void } }
    const open = async () => {
      const navigation = ctx.get('uiWorkspace') as { openSession(id: string): void } | undefined
      navigation?.openSession(sessionId)
      const reference = sessions.retain?.(sessionId, { source: 'sidebarView' })
      try { await reference?.ready } catch { /* The tab body reports its own load error. */ }
      finally { reference?.release() }
      if (cancelled) return
      const summary = sessions.list.getSnapshot().byId[sessionId] as { cwd?: string } | undefined
      setCwd(summary?.cwd)
      setReady(true)
    }
    void open()
    return () => { cancelled = true }
  }, [ctx, sessionId])

  if (!isTabView() || sessionId === undefined) return null
  if (!ready) return <div data-heron-ai-tab-loading="" style={{ padding: 16 }}>正在打开…</div>
  return (
    <div data-heron-ai-tab-root="" style={{ position: 'absolute', inset: 0, overflow: 'hidden' }}>
      <TabContent
        tab={tab}
        paneId="native-tab"
        sessionId={sessionId}
        workspaceKey={cwd}
        cwd={cwd}
        expanded={[]}
        revealed={tab.path ? [tab.path] : []}
        visible
        localeRevision={localeRevision}
        tabsVersion={tabsVersion}
        ctx={ctx}
        store={store}
        onToggleDir={() => {}}
        onReferenceFile={() => {}}
        onSubagentJump={child => {
          const navigation = ctx.get('uiWorkspace') as { openSession(id: string): void } | undefined
          navigation?.openSession(child)
        }}
        onOpenDiff={() => {}}
      />
    </div>
  )
}
