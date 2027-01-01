import type { Context } from '@deepseek-ai/cordis'
import type {
  CompactionSummaryNode, ConversationMatch, ConversationNodeContext, ConversationNodeDefinition,
} from '@deepseek-ai/dsh-client-ui-conversation/client'
import type {} from '@deepseek-ai/dsh-compaction/types'
import { chatNode } from './common.ts'
import { compactSource, compactSummary, updateCompactionState } from './command.ts'

declare module '../contract/chat-nodes.ts' {
  interface ChatNodeDataMap {
    /** Automatic compaction checkpoint marker. */
    compaction: CompactionSummaryNode & {
      native?: { status: 'running' | 'completed' | 'interrupted' | 'failed', duration?: number }
    }
  }
}

interface CompactionState {
  readonly end?: ConversationMatch
  readonly summary?: ConversationMatch
  readonly checkpoint?: ConversationMatch
}

function fallbackState(context: ConversationNodeContext<CompactionState>): CompactionState {
  const summary = context.matches.findLast(match => match.event.type === 'compaction/summary')
  const checkpoint = context.matches.find(match => compactSource(match.event) !== undefined)
  return {
    ...summary === undefined ? {} : { summary },
    ...checkpoint === undefined ? {} : { checkpoint },
  }
}

/** Automatic compaction lifecycle and landed checkpoint Definition. */
export const compactionDefinition: ConversationNodeDefinition<CompactionState> = {
  kind: 'compaction',
  target: 'chat',
  match: (event) => {
    const checkpoint = compactSource(event)
    if (checkpoint !== undefined && checkpoint.sourceCommandId === undefined) {
      return { id: checkpoint.compactionId, role: 'update' }
    }
    if (event.type === 'compaction/start'
      || event.type === 'compaction/summary'
      || event.type === 'compaction/end') {
      if (event.data.sourceCommandId !== undefined) return null
      const compactionId: unknown = event.data.compactionId
      if (typeof compactionId !== 'string' || compactionId === '') return null
      return { id: compactionId, role: event.type === 'compaction/start' ? 'start' : 'update' }
    }
    return null
  },
  start: () => ({}),
  update: (context, match) => match.event.type === 'compaction/end'
    ? { ...context.state, end: match }
    : updateCompactionState(context.state, match),
  buildViewNode: (context) => {
    const state = context.state ?? fallbackState(context)
    const start = context.start ?? context.matches.find(match => match.event.type === 'compaction/start')
    if (start?.event.type === 'compaction/start' && 'native' in start.event.data && start.event.data.native === true) {
      const end = (state.end ?? context.matches.findLast(match => match.event.type === 'compaction/end'))?.event
      const running = end?.type !== 'compaction/end'
      const timed = 'timed' in start.event.data && start.event.data.timed === true
      return chatNode(context, 'compaction', start.event.seq, {
        ...compactSummary(state.summary, start),
        native: {
          status: running ? 'running' : 'status' in end.data && end.data.status === 'failed'
            ? 'failed' : end.data.error ? 'interrupted' : 'completed',
          ...!running && timed ? { duration: Math.max(0, end.time - start.event.time) } : {},
        },
      }, { visibility: running ? 'hidden' : 'visible' })
    }
    // MAF commits the summary directly without replacing any visible user messages.
    const event = state.summary?.event
    const checkpoint = state.checkpoint ?? (event?.type === 'compaction/summary' &&
      'committed' in event.data && event.data.committed === true ? state.summary : undefined)
    if (checkpoint === undefined) return null
    const marker = compactSummary(state.summary, checkpoint)
    return chatNode(context, 'compaction', marker.seq, marker)
  },
}

/**
 * Register the automatic-compaction business contribution.
 * @param ctx - owning UI Conversation context.
 */
export function registerCompactionConversationNode(ctx: Context): void {
  ctx.uiConversation.events.register(compactionDefinition)
}
