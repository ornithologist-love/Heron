import { useEffect, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Button, Input, Modal } from '@deepseek-ai/dsh-client-ui-primitives'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import css from './CodexHistory.module.css'

export const codexLabels = {
  zh: {
    title: 'Codex 历史对话', close: '关闭', back: '返回列表', search: '搜索标题或工作区', loading: '正在读取 Codex 对话…',
    empty: '没有未归档的 Codex 对话', none: '没有匹配的对话', pick: '选择原工作区', retry: '重试',
    hint: '勾选已有工作区的对话导入侧栏，或点击标题打开。发送消息会继续原 Codex 线程。', user: '你',
    all: '全选当前列表', import: '导入所选', saved: '已导入', failed: '部分对话未导入，请检查工作区和会话状态。',
    workspace: '此工作区尚未添加。请在 Heron 中选择下方原目录，再继续对话。',
  },
  en: {
    title: 'Codex conversations', close: 'Close', back: 'Back to list', search: 'Search titles or workspaces', loading: 'Loading Codex conversations…',
    empty: 'No unarchived Codex conversations', none: 'No matches', pick: 'Select original workspace', retry: 'Retry',
    hint: 'Select conversations in registered workspaces to import, or click a title to open. Replies continue the original Codex thread.', user: 'You',
    all: 'Select all shown', import: 'Import selected', saved: 'Imported', failed: 'Some conversations could not be imported. Check the workspace and thread status.',
    workspace: 'Add the original folder below as a Heron workspace to continue this conversation.',
  },
}

type Translate = (key: keyof typeof codexLabels.zh) => string
type Thread = { id: string; title: string; updated: number; imported: boolean }
type Group = { path: string; name?: string; threads: Thread[] }
type Preview = { path: string; rows: { role: string; text: string }[] }
type History = {
  title?: () => string
  list(signal: AbortSignal): Promise<Group[]>
  importThreads(selection: { id: string; path: string }[], signal: AbortSignal): Promise<Record<string, SessionId>>
  open(id: string, signal: AbortSignal): Promise<{ id: SessionId } | Preview>
  pick?: () => Promise<boolean>
}
export function codexHistory() {
  return (globalThis as { heronCodexHistory?: History }).heronCodexHistory
}

type Navigate = (id: SessionId) => Promise<void>
export function mountCodexHistory(t: Translate, navigate: Navigate) {
  const history = codexHistory()
  if (!history) return () => {}
  history.title = () => t('title')
  let dispose: (() => void) | undefined
  function show() {
    if (dispose) return
    const slot = document.createElement('div')
    document.body.append(slot)
    const root = createRoot(slot)
    dispose = () => { root.unmount(); slot.remove(); dispose = undefined }
    root.render(<HistoryDialog history={history!} t={t} navigate={navigate} close={dispose} />)
  }
  window.addEventListener('heron-codex-history', show)
  return () => {
    window.removeEventListener('heron-codex-history', show)
    dispose?.()
    delete history.title
  }
}

function HistoryDialog({ history, t, navigate, close }: { history: History; t: Translate; navigate: Navigate; close(): void }) {
  const [groups, setGroups] = useState<Group[]>()
  const [query, setQuery] = useState('')
  const [preview, setPreview] = useState<Preview & { thread: Thread }>()
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [selected, setSelected] = useState(new Set<string>())
  const current = useRef<AbortController | null>(null)
  async function run(action: (signal: AbortSignal) => Promise<void>) {
    if (current.current) return
    const request = current.current = new AbortController()
    setBusy(true)
    setError('')
    try { await action(request.signal) }
    catch (e) { if (!request.signal.aborted) setError(e instanceof Error ? e.message : String(e)) }
    finally { current.current = null; setBusy(false) }
  }
  const load = () => run(async signal => setGroups(await history.list(signal)))
  useEffect(() => {
    void load()
    return () => current.current?.abort()
  }, [])
  const open = (thread: Thread, pick = false) => run(async signal => {
    if (pick && !await history.pick?.()) return
    signal.throwIfAborted()
    const result = await history.open(thread.id, signal)
    signal.throwIfAborted()
    if ('rows' in result) { setPreview({ ...result, thread }); return }
    await navigate(result.id)
    close()
  })
  const filter = query.trim().toLowerCase()
  const matches = groups?.map(group => ({
    ...group, threads: group.threads.filter(thread =>
      [group.path, group.name, thread.title].some(value => value?.toLowerCase().includes(filter))),
  })).filter(group => group.threads.length)
  const selectable = (group: Group) => group.name ? group.threads.filter(thread => !thread.imported) : []
  function check(rows: Thread[], label: string) {
    const count = rows.filter(row => selected.has(row.id)).length
    return <input type="checkbox" aria-label={label} disabled={busy || !rows.length}
      ref={el => { if (el) el.indeterminate = count > 0 && count < rows.length }}
      checked={count > 0 && count === rows.length} onChange={event => {
        const next = new Set(selected)
        for (const row of rows) event.target.checked ? next.add(row.id) : next.delete(row.id)
        setSelected(next)
      }} />
  }
  const save = () => run(async signal => {
    const rows = groups!.flatMap(group => selectable(group).filter(r => selected.has(r.id)).map(r => ({ id: r.id, path: group.path })))
    const saved = await history.importThreads(rows, signal)
    const first = Object.values(saved)[0]
    if (first) await navigate(first)
    const remaining = rows.filter(row => !saved[row.id])
    if (!remaining.length) { close(); return }
    setSelected(new Set(remaining.map(row => row.id)))
    setGroups(await history.list(signal))
    setError(t('failed'))
  })
  return <Modal open title={preview?.thread.title ?? t('title')} onClose={close} closeLabel={t('close')} className={css.dialog}
    footer={preview ? <>
      <Button variant="outline" disabled={busy} onClick={() => { setPreview(undefined); setError('') }}>{t('back')}</Button>
      {history.pick && <Button variant="primary" disabled={busy} onClick={() => open(preview.thread, true)}>{t('pick')}</Button>}
    </> : <>
      <label className={css.all}>{check(matches?.flatMap(selectable) ?? [], t('all'))}{t('all')}</label>
      <Button variant="primary" disabled={busy || !selected.size} onClick={save}>{t('import')} ({selected.size})</Button>
    </>}>
    <div className={css.body} aria-busy={busy}>
      {!preview && <Input type="search" data-modal-autofocus value={query} aria-label={t('search')} placeholder={t('search')}
        onChange={e => setQuery(e.currentTarget.value)} />}
      <div className={css.note} role="status">{busy ? t('loading') : preview ? t('workspace') : t('hint')}</div>
      {error && <div role="alert">{error} {!groups && <Button variant="outline" onClick={load}>{t('retry')}</Button>}</div>}
      {preview ? <>
        <strong className={css.path}>{preview.path}</strong>
        <div className={css.scroll}>{preview.rows.map((row, index) =>
          <div key={index} className={css.message}><strong>{row.role === 'user' ? t('user') : 'Codex'}</strong>{row.text}</div>)}</div>
      </> : <div className={css.scroll}>
        {matches?.length === 0 && <div className={css.note}>{groups?.length ? t('none') : t('empty')}</div>}
        {matches?.map(group => <details key={group.path} open>
          <summary title={group.path}>{check(selectable(group), group.path)}{group.name || group.path.split(/[\\/]/).filter(Boolean).pop() || group.path}
            <span>{group.threads.length}</span><small>{group.path}</small>
          </summary>
          {group.threads.map(thread => <div key={thread.id} className={css.row}>
            {check(group.name && !thread.imported ? [thread] : [], thread.title)}
            <button type="button" disabled={busy} title={thread.title} onClick={() => open(thread)}>
              <span>{thread.title}</span><time>{thread.imported && t('saved') + ' · '}{new Date(thread.updated).toLocaleDateString()}</time>
            </button>
          </div>)}
        </details>)}
      </div>}
    </div>
  </Modal>
}
