import { useSyncExternalStore } from 'react'
import {
  IconBranchOutlineRegular, IconCheckCircleOutlineRegular, IconClockOutlineRegular, IconWarningOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { service, type FleetService } from '../../../client-ui-workspace/client/fleet/store.ts'
import css from './FleetMessages.module.css'

type Source = { fleetKey?: string; fleetOrigin?: { sessionID: string; name: string; manual: boolean } }
export function hasOrigin(source: unknown) {
  return !!(service() && (source as Source)?.fleetOrigin)
}

export function FleetInjection({ source, text }: { source: unknown; text: string }) {
  const origin = (source as Source)?.fleetOrigin
  const fleet = service()
  if (!origin || !fleet) return null
  return <div className={css.injection} data-manual={origin.manual}>
    <button type="button" title={fleet.t('open')} disabled={!fleet.chats.has(origin.sessionID)}
      onClick={() => void fleet.open(origin.sessionID)}>
      <IconBranchOutlineRegular size={15} />{fleet.t('from')} {origin.name} ↗
    </button>
    <div>{text}</div>
  </div>
}

export function FleetReceipts({ source }: { source: unknown }) {
  const fleet = service()
  const key = (source as Source)?.fleetKey
  if (!fleet || !key) return null
  return <Receipts fleet={fleet} turn={key} />
}

function Receipts({ fleet, turn }: { fleet: FleetService; turn: string }) {
  const rows = useSyncExternalStore(fn => fleet.watch(turn, fn), () => fleet.receipts(turn))
  if (!rows?.length) return null
  return <div className={css.receipts} aria-label={fleet.t('summary')}>
    {rows.map(row => <article key={row.turnID} className={css.receipt} data-status={row.status}>
      <button type="button" disabled={!fleet.chats.has(row.sessionID)} title={fleet.t('open')}
        onClick={() => void fleet.open(row.sessionID)}>
        <IconBranchOutlineRegular size={15} /><b>{row.name}</b> ↗
        <span>{row.status === 'completed' ? <IconCheckCircleOutlineRegular size={14} /> :
          row.status === 'failed' ? <IconWarningOutlineRegular size={14} /> : <IconClockOutlineRegular size={14} />}
          {fleet.t(row.status)}</span>
      </button>
      <div>{row.task}</div>
      {row.result && row.status !== 'completed' && <p>{row.result}</p>}
      {row.result && row.status === 'completed' && <details>
        <summary>{fleet.t('details')}</summary><p>{row.result}</p>
      </details>}
    </article>)}
  </div>
}
