import { useState, type DragEvent } from 'react'
import {
  Button, IconChevronDownOutlineRegular, IconChevronRightOutlineRegular, IconCloseOutlineRegular,
  IconEllipsisOutlineRegular, IconPlusOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { ModelMark } from './FleetSelect.tsx'
import { FleetMark } from './FleetAppearance.tsx'
import { details, type FleetService } from './store.ts'
import css from './FleetList.module.css'

export const fleetDrag = 'application/x-heron-session'
export function FleetList({ fleet, selected }: { fleet: FleetService; selected?: string }) {
  const [folded, setFolded] = useState<string[]>([])
  const [over, setOver] = useState<string>()
  const [dragging, setDragging] = useState(false)
  const [error, setError] = useState('')
  const { t } = fleet
  function drop(id: string) {
    return {
      onDragOver(e: DragEvent) {
        if (!e.dataTransfer.types.includes(fleetDrag)) return
        e.preventDefault()
        e.dataTransfer.dropEffect = 'move'
        setOver(id)
      },
      onDragLeave(e: DragEvent) {
        if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setOver(undefined)
      },
      async onDrop(e: DragEvent) {
        if (!e.dataTransfer.types.includes(fleetDrag)) return
        e.preventDefault()
        setDragging(false)
        setOver(undefined)
        const sessionID = e.dataTransfer.getData(fleetDrag)
        if (!fleet.chats.has(sessionID)) return
        const from = fleet.group(sessionID)?.id ?? null
        if (from === id) return
        setError('')
        try { await fleet.update({ action: 'move', sessionID, id: id || null, from }) }
        catch (reason) { setError(reason instanceof Error ? reason.message : t('error')) }
      },
    }
  }
  return <section className={css.list}>
    <header>Fleet {fleet.groups.length || ''}<Button size="sm" icon={<IconPlusOutlineRegular size={15} />} onClick={() => fleet.show({ mode: 'create' })}>{t('create')}</Button></header>
    {fleet.groups.map(g => {
      const closed = folded.includes(g.id)
      return <div key={g.id} className={over === g.id ? css.over : undefined} {...drop(g.id)}>
        <div className={css.row} data-active={selected === g.leader}>
          <button className={css.name} title={t('main') + ' · ' + (fleet.chats.get(g.leader)?.title ?? g.name)}
            onClick={() => void fleet.open(g.leader)}><FleetMark value={g} /><b>{g.name}</b></button>
          {!!g.members.length && <button aria-expanded={!closed} title={t(closed ? 'expand' : 'fold')}
            onClick={() => setFolded(closed ? folded.filter(id => id !== g.id) : [...folded, g.id])}>
            {g.members.length} {closed ? <IconChevronRightOutlineRegular size={13} /> : <IconChevronDownOutlineRegular size={13} />}</button>}
          <button title={t('add')} onClick={() => fleet.show({ mode: 'add', id: g.id })}><IconPlusOutlineRegular size={15} /></button>
          <button title={t('manage')} onClick={() => fleet.show({ mode: 'manage', id: g.id })}><IconEllipsisOutlineRegular size={15} /></button>
        </div>
        {!closed && g.members.map(id => {
          const c = fleet.chats.get(id)
          return c && <div className={css.member} key={id} data-active={selected === id} draggable
            style={{ borderLeftColor: g.color ? g.color + '90' : undefined }}
            onDragStart={e => { e.dataTransfer.setData(fleetDrag, id); e.dataTransfer.effectAllowed = 'move'; setDragging(true) }}
            onDragEnd={() => { setOver(undefined); setDragging(false) }}>
            <button className={css.name} title={details(fleet, c)} onClick={() => void fleet.open(id)}>
              <ModelMark model={fleet.models.find(m => m.id === c.model)} /><span>{c.title || t('untitled')}</span>{c.active && <i />}</button>
            <button title={t('remove')} onClick={() => fleet.show({ mode: 'remove', sessionId: id })}><IconCloseOutlineRegular size={14} /></button>
          </div>
        })}
      </div>
    })}
    {dragging && <div className={over === '' ? css.over : css.drop} {...drop('')}>{t('dragOut')}</div>}
    {error && <div role="alert">{error}</div>}
  </section>
}
