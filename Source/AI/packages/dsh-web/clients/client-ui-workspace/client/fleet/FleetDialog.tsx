import { useId, useMemo, useState, type FormEvent } from 'react'
import {
  Button, IconCheckOutlineMedium, IconCloseOutlineRegular, IconEditOutlineRegular, IconFolderOpenOutlineRegular,
  IconPlusOutlineRegular, IconSearchOutlineRegular, IconTrashOutlineRegular,
  Input, Modal, SegmentedControl,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { zh } from './labels.ts'
import type { PickIcon } from '../presentation.ts'
import { FleetMark, FleetStyle, randomFleetIcon } from './FleetAppearance.tsx'
import { FleetSelect, ModelMark } from './FleetSelect.tsx'
import { createRoot } from 'react-dom/client'
import { details, listedChat, matchesChat, service, useFleet, type Chat, type Dialog, type FleetAppearance, type FleetService, type Label } from './store.ts'
import css from './FleetDialog.module.css'

export function mountFleet(t: (key: Label) => string, pickIcon: PickIcon) {
  const fleet = service()
  if (!fleet) return () => {}
  const previous = fleet.t
  fleet.t = t
  const slot = document.createElement('div')
  document.body.append(slot)
  const root = createRoot(slot)
  root.render(<Dialogs pickIcon={pickIcon} />)
  return () => {
    root.unmount()
    slot.remove()
    if (fleet.t === t) fleet.t = previous
  }
}

function Dialogs({ pickIcon }: { pickIcon: PickIcon }) {
  const fleet = useFleet()
  const input = fleet?.dialog
  return fleet && input ? <Panel key={[input.mode, input.id, input.sessionId].join('/')} fleet={fleet} input={input} pickIcon={pickIcon} /> : null
}

function Picker({ fleet, list, picked, toggle, single = false, recipients = false }: {
  fleet: FleetService; list: Chat[]; picked: string[]; toggle(id: string): void; single?: boolean; recipients?: boolean
}) {
  const { t } = fleet
  const [filter, setFilter] = useState('')
  const [limit, setLimit] = useState(40)
  const query = filter.trim().toLowerCase()
  const items = !query ? list : list.filter(c => matchesChat(fleet, c, query))
  return <div className={css.picker}>
    {(list.length > 5 || recipients) && <Input type="search" value={filter} aria-label={t('filter')}
      data-modal-autofocus={recipients || undefined} icon={<IconSearchOutlineRegular size={16} />} className={css.search}
      placeholder={t('search')} onChange={e => { setFilter(e.target.value); setLimit(40) }} />}
    <div className={css.rows}>
      {!items.length && <div className={css.empty}>{t('empty')}</div>}
      {items.slice(0, limit).map(c => {
        const checked = picked.includes(c.id)
        const status = c.active ? t('busy') : c.queued?.length ? t('queued') : ''
        const group = fleet.group(c.id)
        const model = fleet.models.find(m => m.id === c.model)
        const subtitle = [recipients && (group?.name || t('other')), details(fleet, c)].filter(Boolean).join(' · ')
        return <button key={c.id} type="button" className={css.row} aria-pressed={checked} onClick={() => toggle(c.id)}
          title={[c.title, subtitle, c.workspace].join('\n')}
          disabled={recipients && !checked && picked.length >= 16}>
          <span className={css.check} data-radio={single}>{checked && <IconCheckOutlineMedium size={12} />}</span>
          <ModelMark model={model} />
          <span className={css.desc}><strong>{fleet.name(c.id) || t('untitled')}</strong><small>{subtitle}</small></span>
          {status && <small className={css.busy}>{status}</small>}
        </button>
      })}
      {items.length > limit && <Button size="sm" onClick={() => setLimit(limit + 40)}>{t('more')}</Button>}
    </div>
  </div>
}

function Panel({ fleet, input, pickIcon }: { fleet: FleetService; input: Dialog; pickIcon: PickIcon }) {
  const { t, groups, models, workspaces } = fleet
  const { mode, sessionId: sessionID = '' } = input
  const group = input.id ? groups.find(g => g.id === input.id) : fleet.group(sessionID)
  const formID = useId()
  const [pending, setPending] = useState(false)
  const [error, setError] = useState('')
  const [draft, setDraft] = useState<FleetAppearance | undefined>(() =>
    mode === 'create' ? randomFleetIcon() : undefined)
  const appearance = draft ?? group ?? {}
  const editing = mode === 'manage' && ((appearance.icon ?? null) !== (group?.icon ?? null) ||
    (appearance.color ?? null) !== (group?.color ?? null) ||
    (['text', 'emoji', 'color'] as const).some(key =>
      (appearance.iconLabel?.[key] ?? null) !== (group?.iconLabel?.[key] ?? null)))
  const [name, setName] = useState(() => {
    if (mode === 'rename') return group?.name ?? ''
    const chat = fleet.chats.get(sessionID)
    if (mode !== 'create' || !chat || (chat.blank && chat.title === zh.untitled)) return ''
    return chat.title.slice(0, 80)
  })
  const [leader, setLeader] = useState(sessionID)
  const [target, setTarget] = useState(groups[0]?.id ?? '')
  const [selected, setSelected] = useState<string[]>(() => mode === 'assign' || mode === 'contact'
    ? fleet.choice(sessionID)?.kind === mode ? fleet.choice(sessionID)!.targets : [] : [])
  const create = mode === 'create', add = mode === 'add'
  const recipients = mode === 'assign' || mode === 'contact'
  const available = models.filter(m => !create || m.externalProtocol !== 'ag-ui')
  const [model, setModel] = useState(() => available.find(m => m.id === fleet.defaultModel())?.id ?? available[0]?.id ?? '')
  const [workspace, setWorkspace] = useState(() => workspaces.find(w => w.path === fleet.chats.get(group?.leader ?? '')?.workspace)?.id ??
    fleet.defaultWorkspace())
  const [createdID, setCreatedID] = useState('')
  const validName = name.trim()
  const revision = fleet.version()
  const candidates = useMemo(() => {
    if (mode === 'assign') return (group?.members ?? []).flatMap(id => fleet.chats.get(id) ?? [])
    if (!create && !add && !recipients) return []
    return Array.from(fleet.chats.values()).filter(c => {
      const grouped = !!fleet.group(c.id)
      if (mode === 'contact' ? c.id === sessionID : grouped) return false
      return c.id === sessionID || listedChat(fleet, c)
    })
  }, [mode, group, sessionID, revision])
  const [fresh, setFresh] = useState(create ? !sessionID : add && !candidates.length)
  const newChat = (create || add) && fresh
  const titleRequired = create || mode === 'rename'
  const draftName = useMemo(() => {
    if (!add || !fresh || !group) return ''
    const base = t('draftName')
    const used = new Set([group.name, ...group.members.map(id => fleet.chats.get(id)?.title)])
    let name = base
    for (let i = 1; used.has(name); i++) name = base + i
    return name
  }, [add, fresh, group, revision, t])
  const leaders = useMemo(() => !create || fresh ? [] : candidates.map(c => {
    const model = models.find(m => m.id === c.model)
    return { id: c.id, label: c.title || t('untitled'), hint: details(fleet, c), icon: <ModelMark model={model} />,
      disabled: model?.externalProtocol === 'ag-ui' ? t('unsupported') : undefined }
  }), [create, fresh, candidates, models, t])
  const members = selected.filter(id => fresh || !create || id !== leader)
  const eligible = !recipients || ((mode !== 'assign' || group?.leader === sessionID) &&
    members.every(id => candidates.some(c => c.id === id)))
  const disabled = pending || (titleRequired && !validName) || (newChat && (!model || !workspace)) ||
    !eligible || (create && !fresh && !leaders.some(item => item.id === leader && !item.disabled)) || (((add && !fresh) || recipients) && !members.length) ||
    (mode === 'join' && !target)
  const close = () => { if (!pending) fleet.show() }
  const toggle = (id: string) => setSelected(previous => previous.includes(id)
    ? previous.filter(x => x !== id) : previous.length < 16 ? [...previous, id] : previous)
  const manage = (mode: Dialog['mode'], sessionId = group?.leader) => fleet.show({ mode, id: group?.id, sessionId })
  async function submit(e: FormEvent) {
    e.preventDefault()
    if (disabled || (mode === 'manage' && !editing)) return
    setError('')
    if (mode === 'contact' || mode === 'assign') {
      fleet.choose(sessionID, { kind: mode, targets: members, ...(mode === 'assign' ? { groupID: group!.id } : {}) })
      close()
      return
    }
    setPending(true)
    try {
      let chatID = createdID
      if (newChat && !chatID) {
        chatID = await fleet.createChat(workspace, model, validName || draftName, !validName)
        setCreatedID(chatID)
      }
      const id = group?.id
      const { icon, color, iconLabel } = appearance
      if (create) await fleet.update({ action: 'create', name: validName, sessionID: fresh ? chatID : leader, members, color, icon, iconLabel })
      else if (mode === 'manage') await fleet.update({ action: 'appearance', id, color, icon, iconLabel })
      else if (add) await fleet.update({ action: 'add', id, members: fresh ? [chatID] : members })
      else if (mode === 'join' || mode === 'remove')
        await fleet.update({ action: 'move', id: mode === 'join' ? target : null, sessionID, from: mode === 'join' ? null : id })
      else await fleet.update({ action: mode, id, sessionID, name: validName })
      fleet.show()
      if (create) await fleet.open(fresh ? chatID : leader)
      else if (mode === 'lead') await fleet.open(sessionID)
      else if (add && fresh) await fleet.open(chatID)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : t('error'))
      setPending(false)
    }
  }
  const segments = <SegmentedControl id={formID + '-source'} className={css.segments} label={t(create ? 'main' : 'members')}
    value={fresh ? 'new' : 'existing'} disabled={!!createdID} onChange={value => setFresh(value === 'new')}
    options={[{ value: 'new', label: t(create ? 'newMain' : 'new') },
      { value: 'existing', label: t(create ? 'choose' : 'existing'), disabled: !candidates.length }]} />
  const hint = mode === 'dissolve' ? 'dissolveHint' : mode === 'lead' ? 'leadHint' : mode === 'remove' ? 'unchanged' : null
  const title = [t(mode), group && !create && mode !== 'contact' && mode !== 'dissolve' && group.name].filter(Boolean).join(' · ')
  const picker = create || (add && !fresh) || recipients
  const editableAppearance = create || mode === 'manage'
  return <Modal open headless title={title} onClose={close} className={css.panel}>
    <form id={formID} onSubmit={submit}>
      <header className={css.header}>
        {!editableAppearance && <FleetMark value={appearance} />}
        <h2 title={title}>{title}</h2>
        <Button size="sm" aria-label={t('close')} onClick={close} className={css.close}><IconCloseOutlineRegular size={16} /></Button>
      </header>
      <fieldset disabled={pending} className={css.body}>
        {add && segments}
        {(titleRequired || newChat) && <label className={css.text}>{t(add ? 'sessionName' : 'name')}
          <Input value={name} maxLength={80} data-modal-autofocus disabled={!!createdID}
            placeholder={add ? draftName : undefined} onChange={e => setName(e.target.value)} />
        </label>}
        {editableAppearance && <FleetStyle t={t} title={(create ? validName : group?.name) || 'Fleet'}
          pickIcon={pickIcon} value={appearance} busy={setPending} error={setError}
          change={next => { setDraft(next); setError('') }} />}
        {create && <div className={css.line}><span>{t('main')}</span>{segments}</div>}
        {newChat && <div className={css.pair}>
          <FleetSelect t={t} label="workspace" value={workspace} disabled={!!createdID} onChange={setWorkspace}
            options={workspaces.map(w => ({ id: w.id, label: w.name || w.path || t('unbound'), hint: w.path,
              icon: <IconFolderOpenOutlineRegular size={16} /> }))} />
          <FleetSelect t={t} label="model" value={model} disabled={!!createdID} onChange={setModel}
            options={available.map(m => ({ id: m.id, label: m.modelName || m.model, group: m.providerName || m.provider,
              icon: <ModelMark model={m} /> }))} />
        </div>}
        {create && !fresh && <FleetSelect t={t} label="main" value={leader} onChange={setLeader} options={leaders} />}
        {mode === 'join' && <FleetSelect t={t} label="join" value={target} onChange={setTarget}
          options={groups.map(g => ({ id: g.id, label: g.name, icon: <FleetMark value={g} size={18} /> }))} />}
        {create && <div className={css.line}><span>{t('members')}</span><small>{t('later')}</small></div>}
        {recipients && <small>{t(members.length >= 16 ? 'limit' : 'oneTime')}</small>}
        {picker && <Picker fleet={fleet} list={create && !fresh ? candidates.filter(c => c.id !== leader) : candidates}
          picked={members} toggle={toggle} recipients={recipients} />}
        {hint && <div className={css.note}><strong>{mode === 'dissolve' ? group?.name : fleet.name(sessionID)}</strong>
          <p>{t(hint)}</p></div>}
        {mode === 'manage' && group && <fieldset className={css.management} disabled={editing}>
          <div className={css.rows}>{[group.leader, ...group.members].map(id => {
            const chat = fleet.chats.get(id)
            const model = models.find(m => m.id === chat?.model)
            const unsupported = model?.externalProtocol === 'ag-ui'
            return chat && <div key={id} className={css.row}>
              <ModelMark model={model} />
              <button type="button" className={css.desc} title={t('open')} onClick={() => { close(); void fleet.open(id) }}>
                <strong>{chat.title}</strong><small>{details(fleet, chat)}</small>
              </button>
              {id === group.leader ? <span className={css.badge}>{t('main')}</span> :
                <><Button size="sm" disabled={unsupported} title={unsupported ? t('unsupported') : undefined} onClick={() => manage('lead', id)}>{t('lead')}</Button>
                  <Button aria-label={t('remove') + ' · ' + chat.title} title={t('remove')} size="sm" onClick={() => manage('remove', id)}>{t('leave')}</Button></>}
            </div>
          })}</div>
          <div className={css.line}>
            <Button size="sm" icon={<IconEditOutlineRegular size={14} />} onClick={() => manage('rename')}>{t('rename')}</Button>
            <Button size="sm" icon={<IconTrashOutlineRegular size={14} />} className={css.danger} onClick={() => manage('dissolve')}>{t('dissolve')}</Button>
          </div>
        </fieldset>}
        {(!eligible || error) && <span role="alert" className={css.danger}>{error || t('unavailable')}</span>}
      </fieldset>
      <footer className={css.footer}>
        {picker && <small>{t('selected')} {members.length}</small>}
        <Button variant="outline" onClick={close}>{t('cancel')}</Button>
        {mode === 'manage' && !editing ? <Button variant="primary" disabled={pending} icon={<IconPlusOutlineRegular size={15} />} onClick={() => manage('add')}>{t('add')}</Button> :
          <Button type="submit" variant="primary" className={mode === 'dissolve' ? css.destructive : undefined} disabled={disabled}>
            {pending ? '…' : t(create ? 'make' : add ? 'addMore' : mode === 'rename' || editing ? 'save' : recipients ? 'ok' : mode)}
          </Button>}
      </footer>
    </form>
  </Modal>
}
