import type { PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import type {} from '@deepseek-ai/dsh-client-ui-conversation/client'
import { Button, IconCloseOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import { useFleet } from './store.ts'
import css from './FleetTarget.module.css'

/** Recipients and references are independent selections for this message. */
export function FleetTarget({ sessionId }: PropsRuntime<'conversation.input.left'>) {
  const fleet = useFleet()
  if (!fleet) return null
  const refs = fleet.refs(sessionId)
  const choice = fleet.choice(sessionId)
  if (!refs.length && !choice) return null
  return <>
    {refs.map(id => {
      const name = fleet.name(id) || fleet.t('unavailable')
      const label = '@ ' + name
      const title = [label, fleet.t('refContext'), fleet.t('one'), fleet.t('removeRef')].join(' · ')
      return <Button key={id} size="sm" className={css.target} title={title} aria-label={title}
        onClick={() => fleet.removeRef(sessionId, id)}>
        <span>{label}</span><IconCloseOutlineRegular size={13} />
      </Button>
    })}
    {choice && (() => {
      const label = choice.kind === 'solo'
        ? fleet.t('solo')
        : fleet.t('sendTo') + ' ' + choice.targets.map(id => fleet.name(id) || fleet.t('unavailable')).join('、')
      const title = [label, fleet.t('one'), fleet.t('reset')].join(' · ')
      return <Button size="sm" className={css.target} title={title} aria-label={title}
        onClick={() => fleet.choose(sessionId, null)}>
        <span>{label}</span><IconCloseOutlineRegular size={13} />
      </Button>
    })()}
  </>
}
