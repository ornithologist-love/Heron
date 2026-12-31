import { useEffect, useId, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { Button, Input, Modal, SegmentedControl } from '@deepseek-ai/dsh-client-ui-primitives'
import type { SessionId } from '@deepseek-ai/dsh-session/types'
import css from './AgentHistory.module.css'

export const historyLabels = {
  zh: {
    title: '历史对话', source: '对话来源', close: '关闭', back: '返回列表', search: '搜索标题或工作区',
    loading: '正在读取历史对话…', importing: '正在导入所选对话…', opening: '正在打开对话…',
    empty: '此来源没有可导入的对话', none: '没有匹配的对话', pick: '选择原工作区', retry: '重试',
    hint: '勾选已有工作区的对话导入侧栏，或点击标题打开。回复会继续原会话。', user: '你',
    all: '全选当前列表', import: '导入所选', saved: '已导入', failed: '部分对话未导入，请检查工作区和会话状态。',
    workspace: '此工作区尚未添加。请在 Heron 中选择下方原目录，再继续对话。',
  },
  en: {
    title: 'Conversation history', source: 'Conversation source', close: 'Close', back: 'Back to list', search: 'Search titles or workspaces',
    loading: 'Loading conversations…', importing: 'Importing selected conversations…', opening: 'Opening conversation…',
    empty: 'No conversations available from this source', none: 'No matches', pick: 'Select original workspace', retry: 'Retry',
    hint: 'Select conversations in registered workspaces to import, or click a title to open. Replies continue the original session.', user: 'You',
    all: 'Select all shown', import: 'Import selected', saved: 'Imported', failed: 'Some conversations could not be imported. Check the workspace and thread status.',
    workspace: 'Add the original folder below as a Heron workspace to continue this conversation.',
  },
}

type Translate = (key: keyof typeof historyLabels.zh) => string
type Thread = { id: string; title: string; updated: number; imported: boolean }
type Group = { path: string; name?: string; threads: Thread[] }
type Preview = { path: string; rows: { role: string; text: string }[] }
type History = {
  title?: () => string
  sources: { id: string; name: string }[]
  list(source: string, signal: AbortSignal): Promise<Group[]>
  importThreads(source: string, selection: { id: string; path: string }[], signal: AbortSignal): Promise<Record<string, SessionId>>
  open(source: string, id: string, signal: AbortSignal): Promise<{ id: SessionId } | Preview>
  pick?: () => Promise<boolean>
}
export function agentHistory() {
  return (globalThis as { heronAgentHistory?: History }).heronAgentHistory
}

type Navigate = (id: SessionId, signal: AbortSignal) => Promise<void>
export function mountAgentHistory(t: Translate, navigate: Navigate) {
  const history = agentHistory()
  if (!history) return () => {}
  history.title = () => t('title')
  let dispose: (() => void) | undefined
  function show() {
    if (dispose || !history?.sources.length) return
    const slot = document.createElement('div')
    document.body.append(slot)
    const root = createRoot(slot)
    dispose = () => { root.unmount(); slot.remove(); dispose = undefined }
    root.render(<HistoryDialog history={history} t={t} navigate={navigate} close={dispose} />)
  }
  window.addEventListener('heron-codex-history', show)
  return () => {
    window.removeEventListener('heron-codex-history', show)
    dispose?.()
    delete history.title
  }
}

function HistoryDialog({ history, t, navigate, close }: { history: History; t: Translate; navigate: Navigate; close(): void }) {
  const sourceListID = useId()
  const [sources] = useState(history.sources)
  const [source, setSource] = useState(sources[0]!.id)
  const sourceName = sources.find(item => item.id === source)!.name
  const [groups, setGroups] = useState<Group[]>()
  const [query, setQuery] = useState('')
  const [preview, setPreview] = useState<Preview & { thread: Thread }>()
  const [error, setError] = useState('')
  type Operation = 'loading' | 'opening' | 'importing'
  const [operation, setOperation] = useState<Operation>()
  const busy = !!operation
  const [selected, setSelected] = useState(new Set<string>())
  const current = useRef<AbortController | null>(null)
  async function run(kind: Operation, action: (signal: AbortSignal) => Promise<void>) {
    if (current.current) return
    const request = current.current = new AbortController()
    setOperation(kind)
    setError('')
    try { await action(request.signal) }
    catch (e) { if (!request.signal.aborted) setError(e instanceof Error ? e.message : String(e)) }
    finally {
      if (current.current === request) { current.current = null; setOperation(undefined) }
    }
  }
  const load = () => run('loading', async signal => {
    const result = await history.list(source, signal)
    signal.throwIfAborted()
    setGroups(result)
  })
  useEffect(() => {
    void load()
    return () => {
      current.current?.abort()
      current.current = null
    }
  }, [source])
  function switchSource(id: string) {
    current.current?.abort()
    setGroups(undefined)
    setSelected(new Set())
    setError('')
    setSource(id)
  }
  const open = (thread: Thread, pick = false) => run('opening', async signal => {
    if (pick && !await history.pick?.()) return
    signal.throwIfAborted()
    const result = await history.open(source, thread.id, signal)
    signal.throwIfAborted()
    if ('rows' in result) { setPreview({ ...result, thread }); return }
    await navigate(result.id, signal)
    signal.throwIfAborted()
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
  const save = () => run('importing', async signal => {
    const rows = groups!.flatMap(group => selectable(group).filter(r => selected.has(r.id)).map(r => ({ id: r.id, path: group.path })))
    const saved = await history.importThreads(source, rows, signal)
    signal.throwIfAborted()
    const first = Object.values(saved)[0]
    if (first) await navigate(first, signal)
    signal.throwIfAborted()
    const remaining = rows.filter(row => !saved[row.id])
    if (!remaining.length) { close(); return }
    setSelected(new Set(remaining.map(row => row.id)))
    setGroups(groups!.map(group => ({ ...group, threads: group.threads.map(thread =>
      saved[thread.id] ? { ...thread, imported: true } : thread) })))
    setError(t('failed'))
  })
  const tabID = !preview && sources.length > 1 ? sourceListID + '-' + source : undefined
  const title = preview?.thread.title ?? (sources.length > 1 ? t('title') : t('title') + ' · ' + sourceName)
  return <Modal open title={title} onClose={close} closeLabel={t('close')} className={css.dialog}
    footer={preview ? <>
      <Button variant="outline" disabled={busy} onClick={() => { setPreview(undefined); setError('') }}>{t('back')}</Button>
      {history.pick && <Button variant="primary" disabled={busy} onClick={() => open(preview.thread, true)}>{t('pick')}</Button>}
    </> : <>
      <label className={css.all}>{check(matches?.flatMap(selectable) ?? [], t('all'))}{t('all')}</label>
      <Button variant="primary" disabled={busy || !selected.size} onClick={save}>{t('import')} ({selected.size})</Button>
    </>}>
    {tabID && <SegmentedControl id={sourceListID} value={source} label={t('source')} className={css.sources}
      options={sources.map(item => ({ value: item.id, label: item.name, title: item.name }))} onChange={switchSource}
      disabled={busy && operation !== 'loading'} />}
    <div className={css.body} aria-busy={busy} key={source} id={tabID && tabID + '-panel'}
      role={tabID ? 'tabpanel' : undefined} aria-labelledby={tabID}>
      {!preview && <Input type="search" data-modal-autofocus value={query} aria-label={t('search')} placeholder={t('search')}
        onChange={e => setQuery(e.currentTarget.value)} />}
      <div className={css.note} role="status">{operation ? t(operation) : preview ? t('workspace') : t('hint')}</div>
      {error && <div role="alert">{error} {!groups && <Button variant="outline" onClick={load}>{t('retry')}</Button>}</div>}
      {preview ? <>
        <strong className={css.path}>{preview.path}</strong>
        <div className={css.scroll}>{preview.rows.map((row, index) =>
          <div key={index} className={css.message}><strong>{row.role === 'user' ? t('user') : sourceName}</strong>{row.text}</div>)}</div>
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
