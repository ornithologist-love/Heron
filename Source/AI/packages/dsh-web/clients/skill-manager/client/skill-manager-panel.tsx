/** Controlled skills catalog, rendered from data supplied by Capabilities. */

import React, { useState } from 'react'
import type {} from '../presentation-options.ts'
import {
  IconChevronDownOutlineRegular, IconChevronRightOutlineRegular,
  IconFolderOpenOutlineRegular, IconQuestionOutlineRegular, IconRefreshOutlineRegular,
  IconSearchOutlineRegular, Input,
} from '@deepseek-ai/dsh-client-ui-primitives'
import type { Translate } from '@deepseek-ai/dsh-client-ui-slots'
import type { SkillManagerKey } from './locales.ts'
import type {
  SkillManagerEntry, SkillManagerState, PresetSkillGroup, PluginSkillGroup, WorkspaceSkillGroup,
} from './store.ts'
import styles from './skill-manager-panel.module.css'

export interface SkillManagerPanelProps {
  state: SkillManagerState
  refresh: () => void
  t: Translate<SkillManagerKey>
  manageProvider?: (provider: string) => React.ReactNode
}

interface RowShared {
  searching: boolean
  t: SkillManagerPanelProps['t']
  manageProvider?: SkillManagerPanelProps['manageProvider']
}

function SkillRow({ row, shared: { t } }: { row: SkillManagerEntry; shared: RowShared }) {
  const disabled = row.disabled === true
  return (
    <li className={styles.skillRow} data-tier={row.tier} data-disabled={disabled || undefined}>
      <div className={styles.skillHeader}>
        <span className={styles.skillChevronSpacer} />
        <span className={styles.skillName}>{row.name}</span>
        <span className={styles.skillDescription}>{row.description}</span>
        <span className={styles.rowMeta}>
          {row.readOnly && <span className={styles.badge} data-badge="readonly">{t('readOnly')}</span>}
          {disabled && <span className={styles.badge} data-badge="disabled">{t('disabledTier')}</span>}
          {!row.modelInvocable && <span className={styles.badge}>{t('userOnly')}</span>}
        </span>
      </div>
    </li>
  )
}
/** One workspace collapsible group of project skills. */
function WorkspaceGroup({ group, shared }: { group: WorkspaceSkillGroup; shared: RowShared }) {
  const { t } = shared
  const [expanded, setOpen] = useState(true)
  const open = shared.searching || expanded
  return (
    <section className={styles.workspaceGroup}>
      <div className={styles.workspaceHeaderRow}>
        <button type="button" className={styles.workspaceHeader} onClick={() => setOpen(v => !v)} aria-expanded={open}>
          {open ? <IconChevronDownOutlineRegular size={14} /> : <IconChevronRightOutlineRegular size={14} />}
          <IconFolderOpenOutlineRegular size={14} />
          <span className={styles.workspaceTitle}>{group.title}</span>
          <span className={styles.tierCount}>{t('count', { count: String(group.skills.length) })}</span>
        </button>
      </div>
      {open && (
        <ul className={styles.rows}>
          {group.skills.map(row => <SkillRow key={row.name} row={row} shared={shared} />)}
        </ul>
      )}
    </section>
  )
}

/** One preset collapsible group of preset-provided skills. */
function PresetGroup({ group, shared }: { group: PresetSkillGroup; shared: RowShared }) {
  const { t } = shared
  const [expanded, setOpen] = useState(true)
  const open = shared.searching || expanded
  return (
    <section className={styles.workspaceGroup}>
      <button type="button" className={styles.workspaceHeader} onClick={() => setOpen(v => !v)} aria-expanded={open}>
        {open ? <IconChevronDownOutlineRegular size={14} /> : <IconChevronRightOutlineRegular size={14} />}
        <IconFolderOpenOutlineRegular size={14} />
        <span className={styles.workspaceTitle}>{window.__DSH_SKILL_MANAGER_OPTIONS__?.presetGroupLabels?.find(rule => group.id.startsWith(rule.prefix))?.label ?? group.id}</span>
        <span className={styles.tierCount}>{t('count', { count: String(group.skills.length) })}</span>
      </button>
      {open && (
        <ul className={styles.rows}>
          {group.skills.map(row => <SkillRow key={`${group.id}:${row.name}`} row={row} shared={shared} />)}
        </ul>
      )}
    </section>
  )
}

/** One plugin-provider collapsible group of bundled plugin skills. */
function PluginGroup({ group, shared }: { group: PluginSkillGroup; shared: RowShared }) {
  const { t } = shared
  const [expanded, setOpen] = useState(true)
  const open = shared.searching || expanded
  return (
    <section className={styles.workspaceGroup}>
      <div className={styles.workspaceHeaderRow}>
        <button type="button" className={styles.workspaceHeader} onClick={() => setOpen(v => !v)} aria-expanded={open}>
          {open ? <IconChevronDownOutlineRegular size={14} /> : <IconChevronRightOutlineRegular size={14} />}
          <IconFolderOpenOutlineRegular size={14} />
          <span className={styles.workspaceTitle}>{group.provider}</span>
          <span className={styles.tierCount}>{t('count', { count: String(group.skills.length) })}</span>
        </button>
        {shared.manageProvider?.(group.provider)}
      </div>
      {open && (
        <ul className={styles.rows}>
          {group.skills.map(row => <SkillRow key={`${group.provider}:${row.name}`} row={row} shared={shared} />)}
        </ul>
      )}
    </section>
  )
}

/** One collapsible top-level tier (system / user / preset / project), closed by default. */
function TierSection({ title, hint, info, count, t, extra, searching, children }: {
  title: string
  hint: string
  info?: string
  count: number
  t: SkillManagerPanelProps['t']
  extra?: React.ReactNode
  searching: boolean
  children: React.ReactNode
}) {
  const [expanded, setOpen] = useState(false)
  const open = searching || expanded
  return (
    <section className={styles.tier}>
      <div className={styles.tierHeaderRow}>
        <button type="button" className={styles.tierHeader} onClick={() => setOpen(v => !v)} aria-expanded={open}>
          {open ? <IconChevronDownOutlineRegular size={14} /> : <IconChevronRightOutlineRegular size={14} />}
          <h3 className={styles.tierTitle}>{title}</h3>
          <span className={styles.tierHint}>{hint}</span>
          <span className={styles.tierCount}>{t('count', { count: String(count) })}</span>
        </button>
        {info !== undefined && (
          <span className={styles.tierInfo} role="tooltip" aria-label={info} onClick={event => event.stopPropagation()}>
            <IconQuestionOutlineRegular size={14} />
            <span className={styles.tierInfoBubble}>{info}</span>
          </span>
        )}
        {extra !== undefined && <span className={styles.tierExtra} onClick={event => event.stopPropagation()}>{extra}</span>}
      </div>
      {open && children}
    </section>
  )
}

export function SkillManagerPanel({ state, refresh, t, manageProvider }: SkillManagerPanelProps) {
  const [search, setSearch] = useState('')
  const query = search.trim().toLowerCase()
  const searching = query.length > 0
  const matches = ({ name, description, provider }: SkillManagerEntry): boolean =>
    !searching || [name, description, provider].some(part => part.toLowerCase().includes(query))
  const shared: RowShared = { searching, t, manageProvider }

  const sectionRules = window.__DSH_SKILL_MANAGER_OPTIONS__?.sections ?? []
  const sectionBuckets = sectionRules.map(rule => ({ rule, skills: new Map<string, SkillManagerEntry>() }))
  const findSection = (id: string) => sectionBuckets.find(({ rule }) => rule.matchPrefixes.some(prefix => id.startsWith(prefix)))
  const addSkill = (section: (typeof sectionBuckets)[number], row: SkillManagerEntry): void => {
    const key = `${row.provider}:${row.name}`
    if (!section.skills.has(key)) section.skills.set(key, row)
  }
  const remainingPresetGroups: PresetSkillGroup[] = []
  for (const group of state.presetGroups) {
    const presetSection = findSection(group.id)
    const remainingSkills: SkillManagerEntry[] = []
    for (const row of group.skills) {
      if (!matches(row)) continue
      const section = findSection(row.provider) ?? presetSection
      if (section === undefined) remainingSkills.push(row)
      else addSkill(section, row)
    }
    if (remainingSkills.length > 0) remainingPresetGroups.push({ ...group, skills: remainingSkills })
  }
  const remainingPluginGroups: PluginSkillGroup[] = []
  for (const group of state.pluginGroups) {
    const skills = group.skills.filter(matches)
    if (skills.length === 0) continue
    const section = findSection(group.provider)
    if (section === undefined) remainingPluginGroups.push({ ...group, skills })
    else for (const row of skills) addSkill(section, row)
  }
  const systemSkills = state.byTier.system.filter(matches)
  const userSkills = state.byTier.user.filter(matches)
  const projectGroups = searching
    ? state.projectGroups.map(group => ({ ...group, skills: group.skills.filter(matches) })).filter(group => group.skills.length > 0)
    : state.projectGroups
  const visibleSections = sectionBuckets.filter(section => section.skills.size > 0)
  const noMatches = state.error === null && [
    systemSkills, userSkills, projectGroups, remainingPresetGroups, remainingPluginGroups, visibleSections,
  ].every(group => group.length === 0)

  const renderRows = (skills: SkillManagerEntry[]) => (
    <ul className={styles.rows}>
      {skills.map(row => <SkillRow key={`${row.provider}:${row.name}`} row={row} shared={shared} />)}
    </ul>
  )

  return (
    <div className={styles.page} data-skill-manager-page>
      <header className={styles.header}>
        <div className={styles.headerActions}>
          <Input
            className={styles.search}
            icon={<IconSearchOutlineRegular size={14} />}
            aria-label={t('search')}
            placeholder={t('search')}
            value={search}
            onChange={event => setSearch(event.currentTarget.value)}
          />
          <button type="button" className={styles.iconButton} aria-label={t('refresh')} onClick={refresh}>
            <IconRefreshOutlineRegular size={14} />
          </button>
        </div>
      </header>
      {state.loading
        ? <p className={styles.notice}>{t('loading')}</p>
        : (
          <>
            {state.error !== null && <p className={styles.error}>{t('error', { message: state.error })}</p>}
            {!state.complete && <p className={styles.notice}>{t('incomplete')}</p>}
            {noMatches && <p className={styles.notice}>{t(searching ? 'noMatches' : 'empty')}</p>}
            <div className={styles.tiers}>
              {systemSkills.length > 0 && (
                <TierSection title={t('tierSystem')} hint={t('tierSystemHint')} info={t('tierSystemInfo')} count={systemSkills.length} searching={searching} t={t}>
                  {renderRows(systemSkills)}
                </TierSection>
              )}
              {userSkills.length > 0 && (
                <TierSection title={t('tierUser')} hint={t('tierUserHint')} info={t('tierUserInfo')} count={userSkills.length} searching={searching} t={t}>
                  {renderRows(userSkills)}
                </TierSection>
              )}
              {visibleSections.map(({ rule, skills }) => (
                <TierSection
                  key={rule.id}
                  title={rule.title}
                  hint={rule.hint ?? ''}
                  info={rule.info}
                  count={skills.size}
                  searching={searching}
                  t={t}
                >
                  <ul className={styles.rows}>
                    {Array.from(skills, ([key, row]) => <SkillRow key={key} row={row} shared={shared} />)}
                  </ul>
                  {skills.size === 0 && <p className={styles.empty}>{t('empty')}</p>}
                </TierSection>
              ))}

              {remainingPluginGroups.length > 0 && (
                <TierSection
                  title={t('tierPlugin')}
                  hint={t('tierPluginHint')}
                  info={t('tierPluginInfo')}
                  count={remainingPluginGroups.reduce((n, g) => n + g.skills.length, 0)}
                  searching={searching}
                  t={t}
                >
                  <div className={styles.workspaces}>
                    {remainingPluginGroups.map(group => <PluginGroup key={group.provider} group={group} shared={shared} />)}
                  </div>
                </TierSection>
              )}

              {remainingPresetGroups.length > 0 && (
                <TierSection
                  title={t('tierCustom')}
                  hint={t('tierCustomHint')}
                  info={t('tierCustomInfo')}
                  count={remainingPresetGroups.reduce((n, g) => n + g.skills.length, 0)}
                  searching={searching}
                  t={t}
                >
                  <div className={styles.workspaces}>
                    {remainingPresetGroups.map(group => <PresetGroup key={group.id} group={group} shared={shared} />)}
                  </div>
                </TierSection>
              )}

              {projectGroups.length > 0 && (
                <TierSection
                  title={t('tierProject')}
                  hint={t('tierProjectHint')}
                  info={t('tierProjectInfo')}
                  count={projectGroups.reduce((n, g) => n + g.skills.length, 0)}
                  searching={searching}
                  t={t}
                >
                  <div className={styles.workspaces}>
                    {projectGroups.map(group => <WorkspaceGroup key={group.id ?? group.title} group={group} shared={shared} />)}
                  </div>
                  {projectGroups.length === 0 && <p className={styles.empty}>{t('empty')}</p>}
                </TierSection>
              )}
            </div>
          </>
        )}
    </div>
  )
}
