import { useEffect, useState, type ReactNode } from 'react'
import type { Context } from '@deepseek-ai/cordis'
import type { MainPanelId } from '@deepseek-ai/dsh-client-ui-layout/client'
import {
  Button, IconSearchOutlineRegular, IconRefreshOutlineRegular, Input, Switch,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { McpManagerSection, NS, type McpServerView, type CustomMcpServer } from '../mcp-manager/client/index.tsx'
import { zh as mcpZh, en as mcpEn, type LocaleKey } from '../mcp-manager/client/locales.ts'
import { SkillManagerPanel, type SkillManagerInjected } from '../skill-manager/client/skill-manager-panel.tsx'
import { zh as skillZh, en as skillEn, type SkillManagerKey } from '../skill-manager/client/locales.ts'
import { createSkillManagerStore, groupByTier, groupByProvider, type SkillManagerEntry } from '../skill-manager/client/store.ts'
import { ConnectorsPanelIcon } from '../mcp-manager/client/ConnectorsPanelIcon.tsx'
import css from './CapabilitiesPanel.module.css'

const zh = {
  connect: '登录', cancel: '取消', waiting: '等待浏览器授权…', signedIn: '登录成功，请新建会话使用。', signInFailed: '登录失败或已超时，请重试。',
  remove: '删除', confirm: '确认删除', enable: '启用', disable: '停用',
  tested: '检查通过',
  customFailed: '请检查服务标识、地址以及是否与现有服务重复。', help: '仅支持 HTTPS 或本机 HTTP。请勿填入凭据或查询参数。新服务默认停用。',
  local: '仅可在本机登录。点击登录后，请在浏览器完成授权。',
  title: '连接器', plugins: '已安装', refresh: '刷新', search: '搜索名称、描述或来源',
  loading: '正在读取…', failed: '无法读取清单，请检查本地配置后刷新。', empty: '暂无可显示的项目。', noMatch: '没有匹配的项目。',
  host: '宿主配置', bundled: '内置', personal: '个人安装', content: '内容包', required: '宿主必需',
  enabled: '已启用', disabled: '已停用', inactive: '未加载', login: '待授权', check: '管理工具',
  allowNew: '默认启用新增工具', allowAll: '全部启用', blockAll: '全部禁用', findTool: '搜索工具名称',
  allowShown: '启用匹配项', blockShown: '禁用匹配项', save: '保存', saved: '已保存', collapse: '收起工具',
  toolHint: '保存后对所有工作区生效。停用的工具将从模型的搜索结果和可调用列表中移除。',
  checking: '正在检查…', unavailable: '检查失败，请检查服务状态或授权。', noTools: '服务未提供工具。', toggle: '切换插件包',
  toggleFailed: '更改未完成，请刷新后重试。', source: '管理来源',
  serversHint: '检查时会连接服务或启动本地进程，仅读取工具清单。',
  pluginsHint: '开关影响整个插件包及其技能和服务。更改后请新建会话。',
}
const en: typeof zh = {
  connect: 'Sign in', cancel: 'Cancel', waiting: 'Waiting for browser…', signedIn: 'Signed in. Start a new chat to use the service.', signInFailed: 'Sign-in failed or expired. Try again.',
  remove: 'Remove', confirm: 'Confirm removal', enable: 'Enable', disable: 'Disable',
  tested: 'Check passed',
  customFailed: 'Check the service ID, URL and existing services for conflicts.', help: 'HTTPS or local HTTP only. Omit credentials and query parameters. New services start disabled.',
  local: 'Sign-in is local only. Click Sign in to authorize in your browser.',
  title: 'Connectors', plugins: 'Installed', refresh: 'Refresh', search: 'Search by name, description or source',
  loading: 'Loading…', failed: 'Unable to load this list. Check the local configuration and refresh.', empty: 'Nothing to display.', noMatch: 'No matches.',
  host: 'Host configuration', bundled: 'Bundled', personal: 'Personal', content: 'Content', required: 'Required by host',
  enabled: 'Enabled', disabled: 'Disabled', inactive: 'Not loaded', login: 'Sign-in required', check: 'Manage tools',
  allowNew: 'Enable new tools by default', allowAll: 'Enable all', blockAll: 'Disable all', findTool: 'Search tool names',
  allowShown: 'Enable matches', blockShown: 'Disable matches', save: 'Save', saved: 'Saved', collapse: 'Hide tools',
  toolHint: 'Applies across workspaces. Disabled tools are excluded from model searches and calls.',
  checking: 'Checking…', unavailable: 'Check the service or its authorization.', noTools: 'No tools advertised.', toggle: 'Toggle package',
  toggleFailed: 'Change failed. Refresh and try again.', source: 'Manage source',
  serversHint: 'Checking connects to the service or starts its local process to list tools only.',
  pluginsHint: 'Changes apply to the entire package, including skills and services. Start a new chat after a change.',
}

type Skill = { name: string, description: string, package?: string, personal?: boolean }
type Server = { name: string, origin?: string, enabled?: boolean, custom?: boolean, transport?: CustomMcpServer['transport'], active: boolean, oauth: boolean, needsLogin?: boolean, package?: string, connectionStatus?: 'connecting' | 'connected', toolNames?: string[] }
type Plugin = {
  name: string, title: string, version: string, kind: string, bundled: boolean, enabled: boolean,
  required: boolean, skills: boolean, servers: { name: string }[]
}
type Inventory = { skills: Skill[] | null, servers: Group[] | null, personal: Server[], plugins: Plugin[] }
type ToolRule = { allowNew: boolean, exceptions: string[] }
type ToolInventory = { tools: string[], rule: ToolRule }
interface Controller {
  local: boolean
  subscribe(callback: () => void): () => void
  list(signal: AbortSignal): Promise<Inventory>
  setEnabled(name: string, enabled: boolean): Promise<void>
  custom(action: Change, input: CustomInput): Promise<void>
  login(name: string, signal: AbortSignal): Promise<void>
  probe(name: string, signal: AbortSignal): Promise<ToolInventory>
  saveTools(name: string, rule: ToolRule): Promise<void>
}
interface Props {
  controller: Controller
  language: () => string
  compact: boolean
  t: (key: keyof typeof zh) => string
  mcp: (key: LocaleKey) => string
  skill: SkillManagerInjected['t']
}

type CustomInput = { name: string, transport?: string, url?: string, oauth?: boolean }
type Change = 'add' | 'enable' | 'disable' | 'remove'
type Group = { title: string, zh?: string, en?: string, icon?: string, servers: Server[] }

const initialSkills = createSkillManagerStore().getSnapshot()

function ToolEditor({ name, inventory, controller, t }: Pick<Props, 'controller' | 't'> & {
  name: string, inventory: ToolInventory
}) {
  const prefix = 'mcp__' + name + '__'
  const names = inventory.tools.map(n => n.slice(prefix.length))
  const [query, setQuery] = useState('')
  const [rule, setRule] = useState(inventory.rule)
  const [state, setState] = useState<'idle' | 'saving' | 'saved' | 'failed'>('idle')
  const busy = state === 'saving'
  const term = query.trim().toLowerCase()
  const shown = names.filter(n => n.toLowerCase().includes(term))
  const exceptions = new Set(rule.exceptions)
  const allowed = (n: string) => rule.allowNew !== exceptions.has(n)
  function update(items: string[], enabled: boolean) {
    for (const n of items) {
      if (enabled === rule.allowNew) exceptions.delete(n)
      else exceptions.add(n)
    }
    setRule({ ...rule, exceptions: [...exceptions] })
    setState('idle')
  }
  async function save() {
    setState('saving')
    try { await controller.saveTools(name, rule); setState('saved') }
    catch { setState('failed') }
  }
  return <section data-tool-panel onClick={e => e.stopPropagation()} onKeyDown={e => e.stopPropagation()}>
    <div className={css.body}>
      <div className={css.header}>
        <strong>{name} · {t('enabled')} {names.filter(allowed).length}/{names.length}</strong>
        <Button size="sm" disabled={busy} onClick={() => void save()}>{state === 'saved' ? t('saved') : t('save')}</Button>
      </div>
      <small>{t('toolHint')}</small>
      {state === 'failed' && <p role="alert">{t('toggleFailed')}</p>}
      <div className={css.actions}>
        <span>{t('allowNew')}</span>
        <Switch checked={rule.allowNew} label={t('allowNew')} disabled={busy} onChange={allowNew => {
          setRule({ allowNew, exceptions: names.filter(n => allowed(n) !== allowNew) })
          setState('idle')
        }} />
      </div>
      <Input value={query} aria-label={t('findTool')} placeholder={t('findTool')} onChange={e => setQuery(e.currentTarget.value)} />
      <div className={css.actions}>
        <Button size="sm" variant="outline" disabled={busy || !shown.length} onClick={() => update(shown, true)}>
          {t(term ? 'allowShown' : 'allowAll')}</Button>
        <Button size="sm" variant="outline" disabled={busy || !shown.length} onClick={() => update(shown, false)}>
          {t(term ? 'blockShown' : 'blockAll')}</Button>
      </div>
      {shown.length ? <ul className={`${css.list} ${css.toolList}`}>{shown.map(n => <li key={n}>
        <span className={css.info}>{n}</span>
        <Switch checked={allowed(n)} disabled={busy} label={n} onChange={v => update([n], v)} />
      </li>)}</ul> : <p role="status">{t(names.length ? 'noMatch' : 'noTools')}</p>}
    </div>
  </section>
}

function Panel({ controller, compact, language, t, mcp, skill }: Props) {
  const [installed, setInstalled] = useState(false)
  const [query, setQuery] = useState('')
  const [revision, setRevision] = useState(0)
  const [data, setData] = useState<Inventory | null>()
  const [search, setSearch] = useState(false)
  const [remove, setRemove] = useState<string>()
  const [message, setMessage] = useState<keyof typeof zh>()
  const [signing, setLogin] = useState<{ name: string, abort: AbortController }>()
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState(false)
  const [check, setCheck] = useState<{ name: string, abort: AbortController }>()
  const [expanded, setExpanded] = useState<string>()
  const [tools, setTools] = useState(new Map<string, ToolInventory | null>())
  const refresh = () => setRevision(n => n + 1)
  useEffect(() => controller.subscribe(refresh), [controller])
  useEffect(() => {
    const abort = new AbortController()
    setData(undefined)
    setTools(new Map())
    setExpanded(undefined)
    setError(false)
    void controller.list(abort.signal).then(
      next => { if (!abort.signal.aborted) setData(next) },
      () => { if (!abort.signal.aborted) setData(null) },
    )
    return () => abort.abort()
  }, [controller, revision])
  useEffect(() => () => check?.abort.abort(), [check, revision])
  useEffect(() => () => signing?.abort.abort(), [signing])
  const watchConnections = data?.personal.some(server => server.connectionStatus)
    || data?.servers?.some(group => group.servers.some(server => server.connectionStatus))
  useEffect(() => {
    if (!watchConnections) return
    const abort = new AbortController()
    let pending = false
    const timer = setInterval(async () => {
      if (pending) return
      pending = true
      try {
        const next = await controller.list(abort.signal)
        if (!abort.signal.aborted) setData(next)
      } catch { /* Keep the last snapshot on a transient inventory failure. */ }
      finally { pending = false }
    }, 5000)
    return () => { clearInterval(timer); abort.abort() }
  }, [controller, revision, watchConnections])

  async function toggle(plugin: Plugin, enabled: boolean) {
    setSaving(true)
    setError(false)
    try { await controller.setEnabled(plugin.name, enabled) }
    catch { setError(true) }
    finally { setSaving(false) }
  }
  async function probe(name: string) {
    if (expanded === name) { setExpanded(undefined); return }
    if (tools.get(name)) { setExpanded(name); return }
    const abort = new AbortController()
    setCheck({ name, abort })
    const result = await controller.probe(name, abort.signal).catch(() => null)
    if (!abort.signal.aborted) {
      setTools(previous => new Map(previous).set(name, result))
      if (result) setExpanded(name)
    }
    setCheck(undefined)
  }

  async function login(name: string) {
    const abort = new AbortController()
    setLogin({ name, abort })
    setMessage(undefined)
    try {
      await controller.login(name, abort.signal)
      setMessage('signedIn')
    } catch {
      if (!abort.signal.aborted) setMessage('signInFailed')
    } finally { setLogin(undefined) }
  }
  async function custom(action: Change, input: CustomInput) {
    setSaving(true)
    setMessage(undefined)
    try {
      await controller.custom(action, input)
      setRemove(undefined)
      setQuery('')
    } catch {
      if (action === 'add') throw new Error(t('customFailed'))
      setMessage('customFailed')
    }
    finally { setSaving(false) }
  }

  function showInstalled(value: boolean, filter = '') {
    setInstalled(value)
    setQuery(filter)
    setSearch(false)
    setMessage(undefined)
    setRemove(undefined)
  }
  const busy = saving || !!check || !!signing
  const term = query.trim().toLowerCase()
  const matches = (...fields: (string | undefined)[]) => fields.join(' ').toLowerCase().includes(term)
  const provider = (name?: string) => data?.plugins.find(p => p.name === name)
  const manage = (name?: string) => name && provider(name) && (
    <Button size="sm" variant="ghost" onClick={() => showInstalled(true, name)}>{t('source')}</Button>
  )
  function status(server: Server) {
    if (signing?.name === server.name) return t('waiting')
    if (check?.name === server.name) return t('checking')
    if (tools.get(server.name) === null) return t('unavailable')
    if (server.connectionStatus) return t(server.connectionStatus === 'connected' ? 'tested' : 'checking')
    if (server.active) return tools.get(server.name) ? t('tested') : t('enabled')
    if (server.needsLogin) return t('login')
    return t(server.enabled === false || provider(server.package)?.enabled === false ? 'disabled' : 'inactive')
  }
  function actions(server: Server, compact = false) {
    const name = server.name
    const pending = signing?.name === name
    const authorize = server.oauth && (server.needsLogin || server.active)
    return <>
      {pending ? <Button size="sm" onClick={() => signing.abort.abort()}>{t('cancel')}</Button> :
        authorize && (!compact || !server.active || tools.get(name) === null) &&
          <Button variant="outline" size="sm" disabled={busy} onClick={() => void login(name)}>{t('connect')}</Button>}
      {server.active && !pending && <Button variant="outline" size="sm" disabled={busy} aria-expanded={expanded === name} onClick={() => void probe(name)}>
        {check?.name === name ? t('checking') : t(expanded === name ? 'collapse' : 'check')}
      </Button>}
      {(!compact || (!server.active && !authorize)) && server.package && manage(server.package)}
      {server.custom && <>
        <Button size="sm" disabled={busy} onClick={() => void custom(server.enabled ? 'disable' : 'enable', { name })}>
          {t(server.enabled ? 'disable' : 'enable')}
        </Button>
        {remove === name ? <>
          <Button size="sm" disabled={busy} onClick={() => setRemove(undefined)}>{t('cancel')}</Button>
          <Button size="sm" disabled={busy} onClick={() => void custom('remove', { name })}>{t('confirm')}</Button>
        </> : <Button size="sm" disabled={busy} onClick={() => setRemove(name)}>{t('remove')}</Button>}
      </>}
    </>
  }
  function result(server: Server) {
    const names = tools.get(server.name)
    return signing?.name === server.name ? <p role="status">{t('waiting')}</p> :
      names === null ? <p role="alert">{t('unavailable')}</p> : null
  }
  const searchBox = <Input value={query} aria-label={t('search')} placeholder={t('search')}
    onChange={event => setQuery(event.currentTarget.value)} />
  if (!installed) {
    const groups = data?.servers?.filter(group => matches(group.title, group.zh, group.en, ...group.servers.map(s => s.name))) ?? []
    const personal = data?.personal.filter(s => matches(s.name, s.origin, s.transport)) ?? []
    const byName = new Map<string, Server>()
    function view(server: Server) {
      byName.set(server.name, server)
      return {
        serverName: server.name,
        status: check?.name === server.name || signing?.name === server.name ? 'connecting' :
          server.connectionStatus ?? (tools.get(server.name) === null ? 'error' : server.active ? 'connected' : 'disconnected'),
        toolNames: server.connectionStatus ? server.toolNames : tools.get(server.name)?.tools,
      }
    }
    const servers: McpServerView[] = groups.flatMap(group => {
      const fallback = group.servers.map(s => s.name).join(' · ')
      const brand = { title: group.title, icon: group.icon, description: { zh: group.zh || fallback, en: group.en || fallback } }
      return group.servers.map(server => ({
        ...view(server),
        connectorPresentation: group.servers.length === 1 ? brand : {
          title: server.name, description: { zh: '', en: '' }, group: { id: 'group:' + group.servers[0]!.name, ...brand },
        },
      }))
    })
    const customServers: CustomMcpServer[] = personal.map(server => ({
      ...view(server), transport: server.transport, url: server.origin,
    }))
    const entries: SkillManagerEntry[] = (data?.skills ?? []).map(row => ({
      name: row.name, description: row.description, provider: row.package || t('host'),
      tier: row.personal ? 'user' : row.package ? 'plugin' : 'system', readOnly: true, modelInvocable: true, userInvocable: true,
    }))
    const catalog = {
      ...initialSkills, loading: data === undefined, error: data !== undefined && !data?.skills ? t('failed') : null,
      byTier: groupByTier(entries), pluginGroups: groupByProvider(entries),
    }
    return <McpManagerSection t={mcp} language={() => language() === 'zh' ? 'zh' : 'en'}
      skillsSlot={{ subscribe: controller.subscribe, getSnapshot: () => true }}
      managed={{
        compact, servers, customServers, refresh, loading: data === undefined,
        skills: <SkillManagerPanel t={skill} refresh={refresh} manageProvider={manage} usePanel={select => select(catalog)} />,
        toolbar: <>
          <Button size="sm" variant="outline" onClick={() => showInstalled(true)}>{t('plugins')}</Button>
          <Button size="sm" aria-label={t('search')} icon={<IconSearchOutlineRegular size={16} />}
            onClick={() => { setSearch(!search); setQuery('') }} />
        </>,
        notice: <>
          {search && searchBox}
          {data !== undefined && !data?.servers && <p role="alert">{t('failed')}</p>}
          {message && <p role={message === 'signedIn' ? 'status' : 'alert'}>{t(message)}</p>}
          {term && !servers.length && !customServers.length && <p role="status">{t('noMatch')}</p>}
        </>,
        hint: t('help'),
        footer: <small className={css.hint}>{t('local')} {t('serversHint')}</small>,
        status: name => {
          const server = byName.get(name)!
          return [status(server), !server.package && server.transport, !server.package && server.oauth && 'OAuth'].filter(Boolean).join(' · ')
        },
        groupStatus: members => t('enabled') + ' ' + members.filter(m => byName.get(m.serverName)?.active).length + '/' + members.length,
        actions: (name, overview) => {
          const server = byName.get(name)!
          return <>{actions(server, overview && !personal.includes(server))}
            {personal.includes(server) && <div className={css.result}>{result(server)}</div>}</>
        },
        toolPanel: name => {
          const inventory = tools.get(name)
          return inventory && <div hidden={expanded !== name}>
            <ToolEditor name={name} inventory={inventory} controller={controller} t={t} />
          </div>
        },
        add: input => custom('add', input),
      }} />
  }

  const rows: ReactNode[] = []
  for (const plugin of data?.plugins ?? []) {
    const features = [plugin.kind === 'agent' ? 'Agent' : t('content'), t(plugin.bundled ? 'bundled' : 'personal'),
      plugin.skills && 'Skills', ...plugin.servers.map(s => 'MCP ' + s.name)].filter(Boolean).join(' · ')
    if (!matches(plugin.name, plugin.title, features)) continue
    rows.push(<li key={plugin.name}>
      <div className={css.info}>
        <strong>{plugin.title || plugin.name}</strong>
        <small>{[plugin.title !== plugin.name && plugin.name, plugin.version, features].filter(Boolean).join(' · ')}</small>
      </div>
      <div className={css.actions}>
        <small>{t(plugin.required ? 'required' : plugin.enabled ? 'enabled' : 'disabled')}</small>
        {!plugin.required && <Switch checked={plugin.enabled} disabled={busy} label={t('toggle') + ' ' + plugin.name}
          onChange={enabled => void toggle(plugin, enabled)} />}
      </div>
    </li>)
  }
  return <section className={compact ? undefined : css.page}>
    <div className={css.body}>
      <div className={css.header}>
        <Button size="sm" onClick={() => showInstalled(false)}>‹ {t('title')}</Button>
        <strong>{t('plugins')}</strong>
        <Button variant="ghost" size="sm" aria-label={t('refresh')} icon={<IconRefreshOutlineRegular size={16} />}
          disabled={busy || data === undefined} onClick={refresh} />
      </div>
      {searchBox}
      <p className={css.hint}>{t('pluginsHint')}</p>
      {error && <p role="alert">{t('toggleFailed')}</p>}
      {rows.length ? <ul className={css.list}>{rows}</ul> :
        <p role="status">{t(data === undefined ? 'loading' : !data ? 'failed' : term ? 'noMatch' : 'empty')}</p>}
    </div>
  </section>
}

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface LocaleNamespaceMap {
    'heron.capabilities': keyof typeof zh
    mcpManager: LocaleKey
    'skill-manager': SkillManagerKey
  }
}

export const inject = ['slots', 'locale', 'heronCapabilities']
export function apply(ctx: Context & { heronCapabilities: Controller }) {
  const controller = ctx.heronCapabilities
  if (!controller.local) return
  const locale = 'heron.capabilities'
  const id = 'connectors' as MainPanelId
  ctx.effect(() => ctx.locale.register(locale, { zh, en }), 'heron-capabilities dictionaries')
  ctx.effect(() => ctx.locale.register(NS, { zh: mcpZh, en: mcpEn }), 'mcp-manager dictionaries')
  ctx.effect(() => ctx.locale.register('skill-manager', { zh: skillZh, en: skillEn }), 'skill-manager dictionaries')
  const mcp = ctx.locale.bind(NS)
  const skill = ctx.locale.bind('skill-manager')
  const t = ctx.locale.bind(locale)
  const label = () => t('title')
  const language = () => ctx.locale.getSnapshot().active
  ctx.slots.inject('main', () => ctx.slots.register({
    name: 'main', key: id, locale, inject: () => ({ controller, language, mcp, skill, compact: false }),
  }, Panel))
  ctx.slots.inject('sidebar.panellist', () => ctx.slots.register({
    name: 'sidebar.panellist', id, order: 5, label, locale,
  }, ConnectorsPanelIcon))
  ctx.slots.inject('settings.plugins.tab', () => ctx.slots.register({
    name: 'settings.plugins.tab', id: 'capabilities', order: 5, label, locale,
    inject: () => ({ controller, language, mcp, skill, compact: true }),
  }, Panel))
}
