import { z } from 'zod'
import type { RequestPermissionRequest, RequestPermissionResponse } from '@agentclientprotocol/sdk'
import type { AcpNativeUserQuestionService } from '../domain/policy/elicitation.ts'

/** Launch options owned by the Cursor CLI. */
export function cursorArgs(args: readonly string[], fullAccess: boolean | undefined): string[] {
  const configured = [...args]
  const sandbox = configured.findIndex(value => /^--sandbox(?:=|$)/.test(value))
  if (fullAccess !== undefined && sandbox >= 0) configured.splice(sandbox, configured[sandbox] === '--sandbox' ? 2 : 1)
  const command = configured.indexOf('acp')
  if (command < 0) return configured
  const flags = [
    ...(!configured.includes('--disable-auto-update') ? ['--disable-auto-update'] : []),
    ...(fullAccess !== undefined || sandbox < 0 ? ['--sandbox', fullAccess ? 'disabled' : 'enabled'] : []),
  ]
  configured.splice(command, 0, ...flags)
  return configured
}

const text = z.string().trim().min(1).max(4096)
const option = z.object({ id: text, label: text })
const request = z.object({
  sessionId: text.optional(),
  questions: z.array(z.object({
    id: text, prompt: text, allowMultiple: z.boolean().nullish(), options: z.array(option).min(1).max(16),
  })).min(1).max(8),
})
const cancelled = () => ({ outcome: { outcome: 'cancelled' as const } })
const unique = (ids: string[]) => new Set(ids).size === ids.length

export interface CursorQuestionBinding {
  readonly userQuestions?: AcpNativeUserQuestionService
  readonly getAgent: () => unknown
}

export async function answerCursorQuestion(binding: CursorQuestionBinding | undefined, params: unknown,
  expectedSession: string, signal?: AbortSignal) {
  const parsed = request.safeParse(params)
  if (!parsed.success || (parsed.data.sessionId !== undefined && parsed.data.sessionId !== expectedSession)) return cancelled()
  const agent = binding?.getAgent()
  if (!agent || !binding?.userQuestions || signal?.aborted) return cancelled()
  const { questions } = parsed.data
  if (!unique(questions.map(item => item.id)) || questions.some(item =>
    !unique(item.options.map(value => value.id)) || !unique(item.options.map(value => value.label)))) return cancelled()
  try {
    const reply = await binding.userQuestions.ask({
      agent, ...(signal === undefined ? {} : { signal }),
      questions: questions.map(item => ({ id: item.id, question: item.prompt, multiSelect: item.allowMultiple === true,
        options: item.options.map(value => ({ label: value.label })) })),
    })
    if (signal?.aborted || reply.answers.length !== questions.length) return cancelled()
    const answers = []
    for (const question of questions) {
      const chosen = reply.answers.find(item => item.id === question.id)
      if (!chosen || chosen.custom?.trim() || !chosen.selected.length || !unique([...chosen.selected])
        || (!question.allowMultiple && chosen.selected.length !== 1)) return cancelled()
      const ids = chosen.selected.flatMap(label => question.options.filter(value => value.label === label).map(value => value.id))
      if (ids.length !== chosen.selected.length) return cancelled()
      answers.push({ questionId: question.id, selectedOptionIds: ids })
    }
    return { outcome: { outcome: 'answered' as const, answers } }
  } catch { return cancelled() }
}

export function isCursorPermissionQuestion(params: RequestPermissionRequest): boolean {
  return params.options.some(item => item.optionId === '__ask_question_skip__')
}

export async function answerCursorPermissionQuestion(binding: CursorQuestionBinding | undefined,
  params: RequestPermissionRequest, signal?: AbortSignal): Promise<RequestPermissionResponse> {
  const block = params.toolCall.content?.find(item => item.type === 'content' && item.content.type === 'text')
  const question = block?.type === 'content' && block.content.type === 'text' ? block.content.text : params.toolCall.title
  const options = params.options.map(({ optionId, name }) => ({ id: optionId, label: name }))
  const answer = await answerCursorQuestion(binding, {
    questions: [{ id: 'cursor-question', prompt: question ?? 'Cursor', options }],
  }, params.sessionId, signal)
  const optionId = answer.outcome.outcome === 'answered' ? answer.outcome.answers[0]?.selectedOptionIds[0] : undefined
  return optionId === undefined ? cancelled() : { outcome: { outcome: 'selected', optionId } }
}
