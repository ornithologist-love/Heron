/** Keep ACP's transport handoff inside one harness protocol stream. */
import type { AgentProtocolTurn } from '@deepseek-ai/dsh-agent'
import type { StreamChunk, UserMessage } from '@deepseek-ai/dsh-llm'
import type { StreamHandoff } from './stream-handoff.ts'

export async function* streamProtocolTurn(
  stream: StreamHandoff,
  turn: Pick<AgentProtocolTurn, 'admitSteering'>,
  resume: (messages: readonly UserMessage[]) => AsyncIterable<StreamChunk>,
  cursor: { nextIndex: number },
): AsyncGenerator<StreamChunk> {
  try {
    for (;;) {
      const segment = stream.segment()[Symbol.asyncIterator]()
      try {
        for (;;) {
          const next = await segment.next()
          if (next.done) break
          if (next.value.type === 'finish' && stream.suspended) continue
          if ('index' in next.value) cursor.nextIndex = Math.max(cursor.nextIndex, next.value.index + 1)
          yield next.value
          if (next.value.type === 'finish') await stream.acknowledgeTerminalFinish()
        }
      } finally { await segment.return?.(undefined) }
      if (!stream.suspended) return
      const messages = await turn.admitSteering()
      if (!messages.length) continue
      yield* resume(messages)
      return
    }
  } finally {
    if (stream.suspended) await stream.drainAfterAbandon()
  }
}
