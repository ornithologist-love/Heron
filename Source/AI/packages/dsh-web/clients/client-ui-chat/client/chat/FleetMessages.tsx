import { type ReactNode, useSyncExternalStore } from 'react'
import {
  IconBranchOutlineRegular, IconCheckCircleOutlineRegular, IconClockOutlineRegular, IconWarningOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { service, type FleetService } from '../../../client-ui-workspace/client/fleet/store.ts'
import css from './FleetMessages.module.css'

type FleetRef = { sessionID: string; name: string }
type Source = { fleetKey?: string; fleetOrigin?: { sessionID: string; name: string; manual: boolean; lookup?: { query: string }; via?: FleetRef }; fleetRefs?: FleetRef[] }
export function FleetInjection({ source, children }: { source: unknown; children: ReactNode }) {
  const origin = (source as Source)?.fleetOrigin
  const fleet = service()
  if (!origin || !fleet) return children
  return <div className={css.injection} data-manual={origin.manual}>
    <button type="button" title={fleet.t('open')} disabled={!fleet.chats.has(origin.sessionID)}
      onClick={() => void fleet.open(origin.sessionID)}>
      <IconBranchOutlineRegular size={15} />{fleet.t('from')} {origin.name} ↗
    </button>
    {origin.lookup && <span>{fleet.t('lookup')} · {origin.lookup.query}</span>}
    {origin.via && <span>{fleet.t('via')} {origin.via.name}</span>}
    {children}
  </div>
}

export function FleetRefs({ source }: { source: unknown }) {
  const refs = (source as Source)?.fleetRefs
  const fleet = service()
  if (!refs?.length || !fleet) return null
  return <div className={css.refs}>
    {refs.map(ref => <button key={ref.sessionID} type="button" title={fleet.t('open')}
      disabled={!fleet.chats.has(ref.sessionID)} onClick={() => void fleet.open(ref.sessionID)}>
      <IconBranchOutlineRegular size={13} /><span>@ {ref.name} ↗</span>
    </button>)}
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
      {row.via && <div>{fleet.t('via')} {row.via.name}</div>}
      {row.lookup && <div>{fleet.t('lookup')} · {row.lookup}</div>}
      {!row.manual && <div>{row.task}</div>}
      {row.result && (row.manual || row.async || row.status !== 'completed') && <p>{row.result}</p>}
      {row.result && !row.manual && !row.async && row.status === 'completed' && <details>
        <summary>{fleet.t('details')}</summary><p>{row.result}</p>
      </details>}
    </article>)}
  </div>
}
