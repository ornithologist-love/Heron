/**
 * dsh-mcp-manager — browser half.
 *
 * Presents registered connectors on the Connectors page with a unified 4-state model,
 * equal-height overview cards, an in-page detail view, and custom MCP server
 * management.
 *
 * @module dsh-mcp-manager/client
 */

import { Fragment, useEffect, useId, useState, type FormEvent, type ReactNode } from 'react'
import {
  Button,
  IconChevronLeftOutlineRegular,
  IconChevronRightOutlineRegular,
  IconPlusOutlineRegular,
  IconRefreshOutlineRegular,
  Input,
  SegmentedTabs,
  StateDot,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { ConnectorCard, connectorGrid } from './connector-card.tsx'
import type { LocaleKey } from './locales.ts'
import { ConnectorsPanelIcon } from './ConnectorsPanelIcon.tsx'
import { connectorOverview, deriveConnectorState, type ConnectorTab, type ConnectorTone } from './state.ts'
import styles from './mcp-manager-section.module.css'

interface ConnectorBrand {
  title: string
  description: { zh: string; en: string }
  icon?: string
}

export interface McpServerView {
  serverName: string
  agentPluginId?: string
  connectorPresentation: ConnectorBrand & { id?: string; group?: ConnectorBrand & { id: string } }
  authorized?: boolean
  toolNames?: string[]
  enabled?: boolean
  status?: string
  error?: string
  authType?: 'none' | 'oauth'
}

export interface CustomMcpServer {
  serverName: string
  transport?: 'stdio' | 'streamable-http' | 'sse'
  url?: string
  command?: string
  args?: string[]
  cwd?: string
  enabled?: boolean
  status?: string
  error?: string
  authType?: 'none' | 'oauth'
  authorized?: boolean
  toolNames?: string[]
  connectorPresentation?: unknown
}

export interface ConnectorDetailService {
  id: string
  name: string
  meta?: string
  actions?: ReactNode
}

export interface ConnectorDetailProps {
  id: string
  name: string
  icon?: string
  description: string
  status: string
  tone: ConnectorTone
  actions?: ReactNode
  notice?: ReactNode
  services?: ConnectorDetailService[]
  servicesTitle?: string
  extra?: ReactNode
}

/** A controlled catalog keeps credentials, probes and server changes with the active host. */
interface ManagedCatalog {
  servers: McpServerView[]
  customServers: CustomMcpServer[]
  loading: boolean
  compact: boolean
  skills: ReactNode
  toolbar: ReactNode
  notice: ReactNode
  hint: string
  footer: ReactNode
  refresh(): void
  status(name: string): string
  groupStatus(members: McpServerView[]): string
  actions(name: string, overview: boolean): ReactNode
  toolPanel(name: string): ReactNode
  add(input: { name: string; transport: 'streamable-http' | 'sse'; url: string; oauth: boolean }): Promise<void>
}

interface McpManagerSectionProps {
  managed: ManagedCatalog
  t: (key: LocaleKey) => string
  language: () => 'zh' | 'en'
}

export const NS = 'mcpManager'

const SERVER_NAME_RE = /^[A-Za-z0-9_-]{1,32}$/
const dotStates: Record<ConnectorTone, 'done' | 'ongoing' | 'error' | 'idle'> = {
  connected: 'done',
  connecting: 'ongoing',
  error: 'error',
  disconnected: 'idle',
}

export function McpManagerSection({ managed, t, language }: McpManagerSectionProps) {
  const { servers, customServers, loading, refresh } = managed
  const [saving, setSaving] = useState(false)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [requestedTab, setRequestedTab] = useState<ConnectorTab>('connectors')
  const tabsId = useId()
  const { showTabs, activeTab } = connectorOverview(requestedTab, true, selectedId)
  const [showAddForm, setShowAddForm] = useState(false)
  const [formError, setFormError] = useState<string>()
  const [newName, setNewName] = useState('')
  const [newTransport, setNewTransport] = useState<'streamable-http' | 'sse'>('streamable-http')
  const [newUrl, setNewUrl] = useState('')
  const [newAuthType, setNewAuthType] = useState<'none' | 'oauth'>('none')

  const renderDetailShell = (detail: ConnectorDetailProps): ReactNode => {
    const localIcon = detail.icon && /^data:image\/(?:svg\+xml,|png;base64,)/.test(detail.icon) ? detail.icon : undefined
    return (
      <div className={styles.detailView} data-connector-detail={detail.id}>
        <div className={styles.header}>
          <div className={styles.headerLeft}>
            <Button
              variant="ghost"
              size="sm"
              icon={<IconChevronLeftOutlineRegular size={16} />}
              onClick={() => setSelectedId(null)}
            >
              {t('backToConnectors')}
            </Button>
          </div>
          <Button
            variant="ghost"
            size="sm"
            className={styles.iconButton}
            icon={<IconRefreshOutlineRegular size={16} />}
            aria-label={t('refresh')}
            title={t('refresh')}
            disabled={loading}
            onClick={() => void refresh()}
          />
        </div>

        <header className={styles.detailHeader}>
          <div className={styles.detailIdentity}>
            <span className={styles.detailIcon} data-branded={localIcon ? '' : undefined} aria-hidden="true">
              {localIcon ? <img src={localIcon} alt="" width={26} height={26} /> : <ConnectorsPanelIcon size={22} />}
            </span>
            <div className={styles.detailMeta}>
              <h2 className={styles.detailTitle}>{detail.name}</h2>
              {detail.description && <p className={styles.detailDesc}>{detail.description}</p>}
              <span className={styles.detailStatus} role="status">
                <StateDot state={dotStates[detail.tone]} size={8} />
                <span>{detail.status}</span>
              </span>
            </div>
          </div>
          {detail.actions && <div className={styles.detailActions}>{detail.actions}</div>}
        </header>

        {detail.notice}

        {detail.services && detail.services.length > 0 && (
          <section className={styles.detailPanel}>
            <div className={styles.panelHeader}>
              <h3 className={styles.panelTitle}>{detail.servicesTitle ?? t('subServices')}</h3>
            </div>
            <div className={styles.flatList}>
              {detail.services.map(service => (
                <Fragment key={service.id}>
                <div className={styles.flatRow}>
                  <div className={styles.flatRowInfo}>
                    <span className={styles.flatRowTitle}>{service.name}</span>
                    {service.meta && <span className={styles.flatRowMeta}>{service.meta}</span>}
                  </div>
                  {service.actions && <div className={styles.flatRowActions}>{service.actions}</div>}
                </div>
                {managed.toolPanel(service.id)}
                </Fragment>
              ))}
            </div>
          </section>
        )}

        {detail.extra}

      </div>
    )
  }

  // Group MCP servers into single cards vs grouped connectors
  const groups = new Map<string, McpServerView[]>()
  const singles: McpServerView[] = []
  for (const server of servers) {
    const group = server.connectorPresentation?.group
    if (!group) singles.push(server)
    else {
      const listForGroup = groups.get(group.id)
      if (listForGroup) listForGroup.push(server)
      else groups.set(group.id, [server])
    }
  }

  const lang = language()

  // Check if selectedId corresponds to a built-in single or group MCP connector
  const selectedSingle = selectedId ? singles.find(s => (s.connectorPresentation.id ?? s.serverName) === selectedId) : undefined
  const selectedGroup = selectedId ? groups.get(selectedId) : undefined
  useEffect(() => {
    if (!loading && selectedId && !selectedSingle && !selectedGroup) setSelectedId(null)
  }, [loading, selectedId, selectedSingle, selectedGroup])

  const wrapSection = (content: ReactNode) => (
    <div className={managed.compact ? undefined : styles.page}>
      <div className={styles.pageInner}>{activeTab === 'connectors' && managed.notice}{content}</div>
    </div>
  )

  const tabId = (tab: ConnectorTab) => `${tabsId}-${tab}`
  const panelId = (tab: ConnectorTab) => `${tabId(tab)}-panel`
  const tab = (value: ConnectorTab, label: LocaleKey) => ({
    value,
    label: <span className={styles.tabLabel} title={t(label)}>{t(label)}</span>,
    id: tabId(value),
    panelId: panelId(value),
  })
  const wrapOverview = (content: ReactNode, actions?: ReactNode) => wrapSection(
    <>
      <div className={styles.header}>
        {showTabs ? (
          <SegmentedTabs<ConnectorTab>
            size="sm"
            className={styles.tabs}
            label={t('tabsLabel')}
            value={activeTab}
            onChange={setRequestedTab}
            items={[
              tab('connectors', 'nav'),
              tab('skills', 'skillsTab'),
            ]}
          />
        ) : <h1 className={styles.pageTitle}>{t('nav')}</h1>}
        {actions}
      </div>
      {showTabs
        ? <div className={styles.tabPanel} role="tabpanel" id={panelId(activeTab)} aria-labelledby={tabId(activeTab)}>{content}</div>
        : content}
    </>,
  )

  if (selectedSingle) {
    const pres = selectedSingle.connectorPresentation
    const id = pres.id ?? selectedSingle.serverName
    const { tone } = deriveConnectorState(selectedSingle, false, false)
    return wrapSection(renderDetailShell({
      id,
      name: pres.title,
      icon: pres.icon,
      description: pres.description[lang],
      status: managed.status(selectedSingle.serverName),
      tone,
      actions: managed.actions(selectedSingle.serverName, false),
      notice: tone === 'error' && selectedSingle.error
        ? <div className={styles.noticeBanner}><p role="alert" className={styles.error}>{selectedSingle.error}</p></div>
        : undefined,
      extra: managed.toolPanel(selectedSingle.serverName),
    }))
  }

  if (selectedGroup && selectedGroup.length > 0) {
    const group = selectedGroup[0].connectorPresentation.group!
    const memberStates = selectedGroup.map(member => ({
      member,
      derived: deriveConnectorState(member, false, false),
    }))
    const connectedCount = memberStates.filter(item => item.derived.tone === 'connected').length
    const groupTone: ConnectorTone = memberStates.some(item => item.derived.tone === 'connecting') ? 'connecting'
      : memberStates.some(item => item.derived.tone === 'error') ? 'error'
        : connectedCount > 0 ? 'connected' : 'disconnected'
    return wrapSection(renderDetailShell({
      id: group.id,
      name: group.title,
      icon: group.icon,
      description: group.description[lang],
      status: managed.groupStatus(selectedGroup),
      tone: groupTone,
      services: memberStates.map(({ member, derived }) => ({
        id: member.serverName,
        name: member.connectorPresentation.title,
        meta: [member.connectorPresentation.description[lang],
          derived.tone === 'error' && member.error ? member.error : managed.status(member.serverName)].filter(Boolean).join(' · '),
        actions: managed.actions(member.serverName, false),
      })),
    }))
  }

  if (activeTab === 'skills') return wrapOverview(managed.skills)

  const handleAddCustomServer = async (event: FormEvent) => {
    event.preventDefault()
    setFormError(undefined)
    const trimmedName = newName.trim()
    if (!SERVER_NAME_RE.test(trimmedName)) {
      setFormError(t('customNameInvalid'))
      return
    }
    if (!/^https?:\/\//.test(newUrl.trim())) {
      setFormError(t('customUrlInvalid'))
      return
    }
    setSaving(true)
    try {
      await managed.add({ name: trimmedName, transport: newTransport, url: newUrl.trim(), oauth: newAuthType === 'oauth' })
      setNewName('')
      setNewUrl('')
      setShowAddForm(false)
    } catch (err) {
      setFormError(err instanceof Error && err.message ? err.message : t('customAddFailed'))
    } finally {
      setSaving(false)
    }
  }

  const connectorCards: ReactNode[] = singles.map(server => {
    const pres = server.connectorPresentation
    const id = pres.id ?? server.serverName
    const derived = deriveConnectorState(server, false, false)
    return (
      <ConnectorCard
        key={server.serverName}
        id={id}
        name={pres.title}
        icon={pres.icon}
        description={pres.description[lang]}
        status={managed.status(server.serverName)}
        tone={derived.tone}
        actions={managed.actions(server.serverName, true)}
        children={managed.toolPanel(server.serverName)}
        onOpen={() => setSelectedId(id)}
      />
    )
  })

  for (const [id, groupServers] of groups) {
    const group = groupServers[0].connectorPresentation.group!
    const memberStates = groupServers.map(member =>
      deriveConnectorState(member, false, false),
    )
    const connectedCount = memberStates.filter(state => state.tone === 'connected').length
    const groupTone: ConnectorTone = memberStates.some(s => s.tone === 'connecting') ? 'connecting'
      : memberStates.some(s => s.tone === 'error') ? 'error'
        : connectedCount > 0 ? 'connected' : 'disconnected'

    connectorCards.push(
      <ConnectorCard
        key={id}
        id={id}
        name={group.title}
        icon={group.icon}
        description={group.description[lang]}
        status={managed.groupStatus(groupServers)}
        tone={groupTone}
        actions={(
          <span className={styles.configureHint}>
            {t('configure')}
            <IconChevronRightOutlineRegular size={14} />
          </span>
        )}
        onOpen={() => setSelectedId(id)}
      />,
    )
  }

  return wrapOverview(
    <>
      {loading && !servers.length && <p className={styles.hint}>{t('loading')}</p>}

      <div className={connectorGrid}>
        {connectorCards}
      </div>

      <section className={styles.customSection}>
        <div className={styles.panelHeader}>
          <h3 className={styles.panelTitle}>{t('customSectionTitle')}</h3>
          <Button
            variant="outline"
            size="sm"
            icon={<IconPlusOutlineRegular size={14} />}
            onClick={() => { setShowAddForm(v => !v); setFormError(undefined) }}
          >
            {showAddForm ? t('cancel') : t('customAdd')}
          </Button>
        </div>

        {showAddForm && (
          <form className={styles.customForm} onSubmit={e => void handleAddCustomServer(e)}>
            <p className={styles.hint}>{managed.hint}</p>
            {formError && <p role="alert" className={styles.error}>{formError}</p>}
            <div className={styles.customFormRow}>
              <label className={styles.field}>
                <span>{t('customServerName')}</span>
                <Input value={newName} onChange={e => setNewName(e.currentTarget.value)} placeholder="my-mcp" />
              </label>
              <label className={styles.field}>
                <span>{t('customTransport')}</span>
                <select
                  className={styles.select}
                  value={newTransport}
                  onChange={e => setNewTransport(e.currentTarget.value as typeof newTransport)}
                >
                  <option value="streamable-http">streamable-http</option>
                  <option value="sse">sse</option>
                </select>
              </label>
            </div>

            <div className={styles.customFormRow}>
              <label className={styles.field}>
                <span>{t('customUrl')}</span>
                <Input value={newUrl} onChange={e => setNewUrl(e.currentTarget.value)} placeholder="https://example.com/mcp" />
              </label>
              <label className={styles.field}>
                <span>{t('customAuthType')}</span>
                <select
                  className={styles.select}
                  value={newAuthType}
                  onChange={e => setNewAuthType(e.currentTarget.value as 'none' | 'oauth')}
                >
                  <option value="none">{t('customAuthNone')}</option>
                  <option value="oauth">{t('customAuthOAuth')}</option>
                </select>
              </label>
            </div>

            <div className={styles.noticeActions}>
              <Button type="submit" variant="primary" size="sm" disabled={saving}>
                {t('customSave')}
              </Button>
            </div>
          </form>
        )}

        {customServers.length > 0 ? (
          <div className={styles.flatList}>
            {customServers.map(server => {
              const derived = deriveConnectorState(server, false, false)
              const endpoint = server.transport === 'stdio'
                ? [server.command, ...(server.args ?? [])].filter(Boolean).join(' ')
                : (server.url ?? '')
              return (
                <Fragment key={server.serverName}>
                  <div className={styles.flatRow}>
                    <div className={styles.flatRowInfo}>
                      <span className={styles.flatRowTitle}>
                        <StateDot state={dotStates[derived.tone]} size={8} />
                        <span>{server.serverName}</span>
                      </span>
                      <span className={styles.flatRowMeta}>
                        {[managed.status(server.serverName), endpoint, server.toolNames?.length ? `${server.toolNames.length} tools` : undefined]
                          .filter(Boolean).join(' · ')}
                      </span>
                    </div>
                    <div className={styles.flatRowActions}>
                      {managed.actions(server.serverName, true)}
                    </div>
                  </div>
                  {managed.toolPanel(server.serverName)}
                </Fragment>
              )
            })}
          </div>
        ) : (
          !showAddForm && <p className={styles.hint}>{t('customEmpty')}</p>
        )}
      </section>
      {managed.footer}
    </>,
    <div className={styles.detailActions}>
      {managed.toolbar}
      <Button
        variant="ghost"
        size="sm"
        className={styles.iconButton}
        icon={<IconRefreshOutlineRegular size={16} />}
        aria-label={t('refresh')}
        title={t('refresh')}
        disabled={loading}
        onClick={() => void refresh()}
      />
    </div>,
  )
}
