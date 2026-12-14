import type { ConversationViewsProps } from '@deepseek-ai/dsh-client-ui-conversation/client'
import type {} from '@deepseek-ai/dsh-client-ui-session/client'
import type { PropsRenderFactories, PropsRuntime } from '@deepseek-ai/dsh-client-ui-slots'

export const SIDECHAT_CONVERSATION = 'better-sidebar.sidechat.conversation'

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface SlotMap {
    [SIDECHAT_CONVERSATION]: { kind: 'single'; scope: 'session' }
  }
}

function SidechatChatView({ renderSlot, hideInheritedSeed }: ConversationViewsProps & { hideInheritedSeed?: boolean }) {
  const props = { view: 'chat', hideInheritedSeed } as const
  return renderSlot('conversation.session', props)
}

export function SidechatConversation({
  useSession, useConversation, useSessions, renderFactorySlot,
}: PropsRuntime<typeof SIDECHAT_CONVERSATION> & PropsRenderFactories) {
  const session = useSession(value => value)
  const hasActiveTargets = useConversation(value => value.activeTargets.size > 0)
  const summaryBlank = useSessions(state => state.byId[session.sessionId]?.blank)
  const blank = !hasActiveTargets && !session.running && !session.promptAttempted
    && (session.blank || session.awaitingFirstTurn)
  const hero = blank && (session.openState === 'open' || summaryBlank === true)
  const phase = blank && session.openState === 'loading' && !hero ? 'settling' : hero ? 'hero' : 'active'
  const props = { variant: 'embedded', phase, hero, hideInheritedSeed: true } as const
  return renderFactorySlot('conversation.content', props, { slots: { views: SidechatChatView } })
}
