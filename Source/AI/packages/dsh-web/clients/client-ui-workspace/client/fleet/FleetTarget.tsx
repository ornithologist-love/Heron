import type { PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'
import type {} from '@deepseek-ai/dsh-client-ui-conversation/client'
import { Button, IconCloseOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import { useFleet } from './store.ts'
import css from './FleetTarget.module.css'

/** Only the override for the next message is visible in the editor. */
export function FleetTarget({ sessionId }: PropsRuntime<'conversation.input.left'>) {
  const fleet = useFleet()
  const choice = fleet?.choice(sessionId)
  if (!fleet || !choice) return null
  const label = choice.kind === 'solo' ? fleet.t('solo') : '@ ' + choice.targets.map(fleet.name).join('、')
  const title = [label, fleet.t('one'), fleet.t('reset')].join(' · ')
  return <Button size="sm" className={css.target} title={title} aria-label={title}
    onClick={() => fleet.choose(sessionId, null)}>
    <span>{label}</span><IconCloseOutlineRegular size={13} />
  </Button>
}
