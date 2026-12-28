import { useEffect, useState } from 'react'
import css from './AgentEditor.module.css'

type Model = { id: string; provider: string; providerName: string; model: string; modelName: string; gateway: boolean; externalProtocol?: string; externalRoute?: string }
export type AgentHost = {
  info: { models: Model[]; gatewayOnly: boolean; allowAgentOrchestration: boolean }
  api<T>(path: string, data?: unknown): Promise<T>
}
type Definition = {
  name: string; displayName?: string; description?: string; avatar?: string; instructions: string
  access: string; lifetime: string; model?: string; tokenQuota?: number
  execution?: { provider?: string; external?: string; reasoningEffort?: string }
  allowedTools?: string[]; skills?: string[]; delegates?: string[]
}
type Entry = { source: 'custom' | 'builtin' | 'plugin'; definition: Definition }
type Defaults = { modelID: string | null; parallelism: number; readOnly: boolean }
type Catalog = { revision: string; agents: Entry[]; defaults: Defaults }
const access: Record<string, string> = { ReadOnly: '仅查看', WorkspaceWrite: '工作区内修改', FullAccess: '完全权限' }
const sources = { custom: '自定义', builtin: '内置', plugin: '插件' }
const empty: Definition = { name: '', instructions: '', access: 'ReadOnly', lifetime: 'Persistent' }
const split = (value: string) => [...new Set(value.split(/[\s,，]+/).filter(Boolean))]
const route = (d: Definition) => d.execution?.external ? '外部 · ' + d.execution.external
  : d.model ? (d.execution?.provider || '当前渠道') + ' / ' + d.model : '跟随主会话'

export function createAgentEditor(host: AgentHost) {
  return function AgentEditor() {
    const [catalog, setCatalog] = useState<Catalog>()
    const [advanced, setAdvanced] = useState(false)
    async function saveDefaults(change: Partial<Defaults>) {
      if (!catalog || busy) return
      setBusy(true)
      setError('')
      setMessage('')
      try {
        const defaults = await host.api<Defaults>('agent-definitions/defaults', { ...catalog.defaults, ...change })
        setCatalog({ ...catalog, defaults })
        setMessage('已保存，下一轮生效')
      } catch (e) { setError(e instanceof Error ? e.message : '保存失败') }
      finally { setBusy(false) }
    }
    const [draft, setDraft] = useState<Definition>()
    const [original, setOriginal] = useState<string>()
    const [error, setError] = useState('')
    const [busy, setBusy] = useState(false)
    const [message, setMessage] = useState('')
    const [query, setQuery] = useState('')
    const [expanded, setExpanded] = useState('')
    const [removing, setRemoving] = useState('')
    async function request(change?: object, notice = '', focus = '') {
      setBusy(true)
      setError('')
      try {
        setCatalog(await host.api<Catalog>('agent-definitions', change))
        setDraft(undefined)
        setQuery('')
        setExpanded(focus)
        setRemoving('')
        setMessage(notice)
      } catch (e) { setError(e instanceof Error ? e.message : '加载失败') }
      finally { setBusy(false) }
    }
    useEffect(() => { void request() }, [])
    function edit(value: Definition, id?: string) {
      setRemoving('')
      setOriginal(id)
      setDraft(value)
      setMessage('')
      setError('')
    }
    const models = host.info.models.filter(m => !m.gateway && (!m.externalProtocol || m.externalRoute || ['acp', 'codex'].includes(m.externalProtocol)))
    const rows = catalog?.agents.filter(({ definition: d }) =>
      [d.name, d.displayName, d.description].join(' ').toLowerCase().includes(query.trim().toLowerCase()))
    const external = draft?.execution?.external
    const selected = models.findIndex(m => external ? m.externalProtocol && (m.externalRoute ?? m.model) === external :
      !m.externalProtocol && m.provider === draft?.execution?.provider && m.model === draft?.model)
    const modelLabel = (m: Model) => `${(m.externalRoute ? m.providerName : m.externalProtocol) || m.providerName || m.provider} / ${m.modelName || m.model}`
    const patch = (change: Partial<Definition>) => setDraft(d => d && { ...d, ...change })
    return <div className={css.editor}>
      <header>
        <strong>{draft ? original ? '编辑 Agent' : '新建 Agent' : 'Agent 编排'}</strong>
        {!draft && <button disabled={busy} onClick={() => request()}>刷新</button>}
      </header>
      {error && <p role="alert">{error}</p>}
      {message && <p role="status">{message}</p>}
      {!draft ? <>
        {catalog && <fieldset disabled={busy}>
          <p>选择编排模式后，主 Agent 按任务分工，子 Agent 默认沿用当前会话的模型和授权。</p>
          <label>默认子 Agent 模型<select value={catalog.defaults.modelID ?? ''} onChange={e => saveDefaults({ modelID: e.target.value || null })}>
            <option value="">跟随主会话</option>
            {catalog.defaults.modelID && !models.some(m => m.id === catalog.defaults.modelID) &&
              <option value={catalog.defaults.modelID}>原模型不可用，请重新选择</option>}
            {models.map(m => <option key={m.id} value={m.id}>{modelLabel(m)}</option>)}
          </select></label>
          <div className={css.row}>
            <label>最大并行请求数<select value={catalog.defaults.parallelism} onChange={e => saveDefaults({ parallelism: Number(e.target.value) })}>
              {Array.from({ length: 16 }, (_, i) => <option key={i}>{i + 1}</option>)}
            </select></label>
            <label>子 Agent 工作区权限<select value={catalog.defaults.readOnly ? 'read' : 'inherit'} onChange={e => saveDefaults({ readOnly: e.target.value === 'read' })}>
              <option value="inherit">继承主会话</option><option value="read">仅查看</option>
            </select></label>
          </div>
        </fieldset>}
        <details open={advanced} onToggle={e => setAdvanced(e.currentTarget.open)}>
        <summary>高级 · Agent 编辑器</summary>
        <footer><button className={css.primary} disabled={!catalog || busy} onClick={() => edit(empty)}>＋ 新建</button></footer>
        <input type="search" placeholder="搜索名称、ID 或职责" value={query} onChange={e => setQuery(e.target.value)} />
        {rows?.length === 0 && <p>没有匹配的 Agent</p>}
        {rows?.map(({ definition: d, source }) => <details key={d.name} open={expanded === d.name}>
          <summary onClick={e => { e.preventDefault(); setRemoving(''); setExpanded(expanded === d.name ? '' : d.name) }}><b>{d.avatar || '◇'} {d.displayName || d.name}</b> · {sources[source]} · {access[d.access]}</summary>
          {d.description && <p>{d.description}</p>}
          <p>{d.instructions}</p>
          <p>{route(d)} · {d.lifetime === 'Ephemeral' ? '临时' : '持久'}</p>
          <footer>
            <button disabled={busy} onClick={() => edit({ ...d, name: '', displayName: (d.displayName || d.name) + ' 副本' })}>复制为新角色</button>
            {source === 'custom' && <>
              <button disabled={busy} onClick={() => edit(d, d.name)}>编辑</button>
              {removing === d.name ? <>
                <span>删除此角色？历史会话会保留。</span>
                <button disabled={busy} onClick={() => setRemoving('')}>取消</button>
                <button disabled={busy} className={css.danger} onClick={() =>
                  request({ revision: catalog?.revision, original: d.name }, '已删除 ' + d.name)}>确认删除</button>
              </> : <button disabled={busy} className={css.danger} onClick={() => setRemoving(d.name)}>删除</button>}
            </>}
          </footer>
        </details>)}
        </details>
      </> : <form onSubmit={e => {
        e.preventDefault()
        const values = new FormData(e.currentTarget)
        const definition = { ...draft }
        for (const key of ['allowedTools', 'skills', 'delegates'] as const)
          definition[key] = values.has(key) ? split(String(values.get(key))) : undefined
        void request({ revision: catalog?.revision, original, definition }, '已保存 ' + draft.name + '，下一轮生效', draft.name)
      }}>
        <fieldset disabled={busy}>
          <div className={css.row}>
            <label>名称<input value={draft.displayName ?? ''} placeholder="代码审查员" onChange={e => patch({ displayName: e.target.value })} /></label>
            <label>Agent ID<input required readOnly={!!original} pattern="[a-z][a-z0-9_\-]{0,63}" title="小写字母开头，可包含数字、下划线和连字符" placeholder="code-review" value={draft.name} onChange={e => patch({ name: e.target.value })} /></label>
            <label>头像<input maxLength={16} placeholder="🔍" value={draft.avatar ?? ''} onChange={e => patch({ avatar: e.target.value })} /></label>
          </div>
          <label>职责<input value={draft.description ?? ''} placeholder="告诉主 Agent 什么时候派发给我" onChange={e => patch({ description: e.target.value })} /></label>
          <label>系统提示词<textarea required rows={5} value={draft.instructions} onChange={e => patch({ instructions: e.target.value })} /></label>
          <label>执行器与模型<select value={selected >= 0 ? String(selected) : draft.model || external ? 'saved' : ''} onChange={e => {
            const m = e.target.value ? models[Number(e.target.value)] : undefined
            if (m?.externalProtocol && (draft.allowedTools || draft.skills || draft.delegates)) {
              setError('外部执行器自行管理工具，请先取消下方的名单限制。')
              return
            }
            setError('')
            patch({ model: m && !m.externalProtocol ? m.model : undefined,
              execution: m?.externalProtocol ? { external: m.externalRoute ?? m.model } : { provider: m?.provider } })
          }}>
            <option value="">跟随主会话</option>
            {selected < 0 && (draft.model || external) && <option value="saved">{route(draft)}（保留原配置）</option>}
            {models.map((m, i) => <option key={m.id} value={i}>{modelLabel(m)}</option>)}
          </select></label>
          <div className={css.row}>
            <label>权限上限<select value={draft.access} onChange={e => patch({ access: e.target.value })}>
              {Object.entries(access).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
            </select></label>
            <label>子会话<select value={draft.lifetime} onChange={e => patch({ lifetime: e.target.value })}>
              <option value="Persistent">持久 · 可续跑</option><option value="Ephemeral">临时 · 用完释放</option>
            </select></label>
          </div>
          {draft.access === 'FullAccess' && <p>仅在主会话已授权时允许本机命令执行。</p>}
          <details><summary>推理、配额与能力范围</summary>
            <div className={css.row}>
              <label>推理强度<select value={draft.execution?.reasoningEffort ?? ''} onChange={e => patch({ execution: { ...draft.execution, reasoningEffort: e.target.value || undefined } })}>
                <option value="">默认</option>{['minimal','low','medium','high','xhigh','max'].map(v => <option key={v}>{v}</option>)}
              </select></label>
              <label>每轮 Token 配额<input type="number" min={1} max={2147483647} placeholder="不额外限制" value={draft.tokenQuota ?? ''} onChange={e => patch({ tokenQuota: Number(e.target.value) || undefined })} /></label>
            </div>
            {external ? <p>外部执行器自行管理工具和技能。</p> :
              (['allowedTools', 'skills', 'delegates'] as const).map(key => <div key={key}>
                <label className={css.check}><input type="checkbox" checked={draft[key] != null} onChange={e => patch({ [key]: e.target.checked ? [] : undefined })} />
                  {{ allowedTools: '限制工具', skills: '限制技能', delegates: '接管主会话后可委派的 Agent' }[key]}</label>
                {draft[key] && <input name={key} defaultValue={draft[key]?.join(', ')} placeholder="填写 ID，用逗号分隔。留空则全部禁用" onChange={e => patch({ [key]: split(e.target.value) })} />}
              </div>)}
          </details>
          <footer><button type="button" onClick={() => { setDraft(undefined); setError('') }}>取消</button>
            <button className={css.primary} disabled={!draft.instructions.trim()} type="submit">保存</button></footer>
        </fieldset>
      </form>}
    </div>
  }
}
