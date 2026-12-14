import { createElement as h, useEffect, useRef, useState, type ReactNode } from 'react'
import type { PropsLocale, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import type { RemoteStreamFactory } from '@deepseek-ai/dsh-api-gateway/client'
import type { AcpRemoteLike, AcpAgentSessionSnapshotView } from '../data/acp-remote.ts'
import { agentSessionStream } from '../data/agent-session-stream.ts'
import { formatContextTokenCount } from './agent-session-controls.ts'
import css from './AcpContextMeter.module.css'

type Props = PropsRuntime<'conversation.composer.dock'> &
  PropsLocale<'acpActivity'> & {
    readonly remote: AcpRemoteLike
    readonly streamFactory: RemoteStreamFactory
  }

/** Ring geometry matching the native composer context meter: 14px viewBox, 2px stroke. */
const RADIUS = 5.5
const CIRCUMFERENCE = 2 * Math.PI * RADIUS

/**
 * Bounded occupancy from an Agent-reported context reading.
 * @param usage - the Agent's reported used/size reading, absent when it reports none.
 * @returns rounded percent, or null until the Agent reports a usable capacity.
 */
export function acpContextPercent(usage: AcpAgentSessionSnapshotView['contextUsage']): number | null {
  if (usage === null || usage === undefined) return null
  if (!Number.isFinite(usage.used) || !Number.isFinite(usage.size) || usage.size <= 0) return null
  return Math.min(100, Math.max(0, Math.round((usage.used / usage.size) * 100)))
}

/**
 * Ambient context-occupancy ring for an ACP session. The native composer meter reads the
 * DSH token-meter projection, which an external Agent never writes; this entry renders the
 * Agent's own `usage_update` reading instead. An Agent that reports no context usage
 * (Cursor) renders nothing, so the dock row keeps its native entries.
 */
export function AcpContextMeter({ sessionId, t, remote, streamFactory }: Props): ReactNode {
  const [usage, setUsage] = useState<AcpAgentSessionSnapshotView['contextUsage']>(null)
  const activeSession = useRef(sessionId)
  activeSession.current = sessionId

  useEffect(() => {
    let live = true
    setUsage(null)
    const stream = agentSessionStream(
      remote,
      streamFactory,
      sessionId,
      (snapshot) => {
        if (!live || activeSession.current !== sessionId) return
        // A snapshot for another Session must never answer this dock entry's reading.
        setUsage(snapshot?.sessionId === sessionId ? snapshot.contextUsage : null)
      },
      () => {
        if (live) setUsage(null)
      },
    )
    stream.start()
    return () => {
      live = false
      void stream.dispose()
    }
  }, [remote, streamFactory, sessionId])

  const percent = acpContextPercent(usage)
  if (percent === null || usage === null) return null

  const reading = `${percent}%`
  const label = t('agentContextUsage', {
    used: formatContextTokenCount(usage.used),
    size: formatContextTokenCount(usage.size),
    percent,
  })
  return h(
    'span',
    { className: css.root, 'data-acp-context-usage': reading },
    // A static reading has no dialog, so the full figure stays reachable on hover and to assistive technology.
    h(
      'span',
      { className: css.pill, role: 'img', 'aria-label': label, title: label },
      h(
        'svg',
        { viewBox: '0 0 14 14', width: 14, height: 14, 'aria-hidden': true },
        h('circle', { className: css.track, cx: 7, cy: 7, r: RADIUS }),
        h('circle', {
          className: css.fill,
          cx: 7,
          cy: 7,
          r: RADIUS,
          strokeDasharray: `${(CIRCUMFERENCE * percent) / 100} ${CIRCUMFERENCE}`,
          transform: 'rotate(-90 7 7)',
        }),
      ),
      h('span', { className: css.label }, reading),
    ),
  )
}
