import { randomUUID, createHash } from 'node:crypto'
import { readSse } from './sse.mjs'

export class AguiError extends Error {
  constructor(code, message, details = {}) { super(message); this.name = 'AguiError'; this.code = code; this.details = details }
}

export const messageText = message => typeof message.content === 'string' ? message.content
  : (message.content ?? []).filter(block => block.type === 'text').map(block => block.text).join('\n')

export function standardRequest(context) {
  return { threadId: context.continuation.threadId, runId: context.runId,
    state: {}, tools: [], context: [], forwardedProps: { ...context.options, model: context.model },
    messages: context.messages.filter(message => ['user', 'assistant', 'system', 'developer'].includes(message.role))
      .map(message => ({ id: String(message.id ?? randomUUID()), role: message.role, content: messageText(message) })) }
}

export function usageOf(value) {
  if (Array.isArray(value)) {
    const values = value.map(usageOf).filter(Boolean)
    return values.length ? values.reduce((sum, item) => Object.fromEntries(Object.keys(item).map(key => [key, (sum[key] ?? 0) + item[key]])), {}) : undefined
  }
  if (!value || typeof value !== 'object') return undefined
  if (!Object.values(value).some(item => typeof item === 'number' && Number.isFinite(item))) return undefined
  const number = (...values) => values.find(value => typeof value === 'number' && Number.isFinite(value) && value >= 0) ?? 0
  const input = number(value.input_tokens, value.prompt_tokens, value.inputTokens)
  const output = number(value.output_tokens, value.completion_tokens, value.outputTokens)
  const cached = number(value.cached_input_tokens, value.cachedInputTokens, value.cache_read_tokens)
  const total = number(value.total_tokens, value.totalTokens, input + output)
  return { inputTokens: Math.max(0, input - cached), outputTokens: output, cacheReadTokens: cached, totalTokens: total }
}

/** One HTTP run. Providers customize wire envelopes; stream ownership stays here. */
export async function* runAgui(provider, input, { credentials, fetch: fetcher = globalThis.fetch } = {}) {
  const lifetime = new AbortController(), signal = input.signal ? AbortSignal.any([input.signal, lifetime.signal]) : lifetime.signal
  const endpoint = typeof provider.endpoint === 'function' ? await provider.endpoint(input) : provider.endpoint
  const url = new URL(endpoint)
  if (!['http:', 'https:'].includes(url.protocol)) throw new AguiError('AGUI_ENDPOINT_INVALID', 'AG-UI requires an HTTP endpoint')
  const binding = createHash('sha256').update(JSON.stringify([url.href, input.cwd ?? ''])).digest('hex')
  let continuation = input.continuation?.binding === binding ? { ...input.continuation }
    : { binding, threadId: randomUUID() }
  const checkpoint = async patch => {
    continuation = { ...continuation, ...patch }
    await input.checkpoint?.(continuation)
  }
  const context = { ...input, continuation, runId: randomUUID(), signal, options: input.options ?? {} }
  const headers = new Headers({ 'Content-Type': 'application/json', Accept: 'text/event-stream' })
  if (provider.credential) {
    const value = await credentials?.resolve(provider.credential)
    const token = typeof value === 'string' ? value : value?.value
    if (!token) throw new AguiError('AGUI_CREDENTIAL_MISSING', 'Configure the AG-UI credential before sending')
    headers.set('Authorization', `Bearer ${token}`)
  }
  const extraHeaders = await (typeof provider.headers === 'function' ? provider.headers(context, credentials) : provider.headers)
  for (const [key, value] of Object.entries(extraHeaders ?? {})) if (value !== undefined && value !== '') headers.set(key, String(value))
  await provider.auth?.(headers, context, credentials)
  const body = await (provider.buildRequest ?? standardRequest)(context)
  let index = 0, currentText, currentReasoning, terminal = false, failed = false
  const blocks = new Map(), tools = new Map(), stepUsage = new Map()
  let finalUsage
  const report = activity => input.reportActivity?.(activity)
  const bounded = value => String(value ?? '').slice(-65536)
  try {
    signal.throwIfAborted()
    await checkpoint({ pending: true })
    const response = await fetcher(url, { method: 'POST', headers, body: JSON.stringify(body), signal, redirect: 'error' })
    if (!response.ok) throw new AguiError('AGUI_HTTP_ERROR', `AG-UI HTTP ${response.status}`, { status: response.status })
    async function* events() {
      if (response.headers.get('content-type')?.includes('application/json')) {
        yield await response.json(); return
      }
      if (!response.body) throw new AguiError('AGUI_EMPTY_STREAM', 'AG-UI returned no event stream')
      for await (const frame of readSse(response.body, signal)) {
        if (frame.data.trim() === '[DONE]') { terminal = true; if (provider.drainAfterDone) continue; break }
        let event
        try { event = JSON.parse(frame.data) } catch { throw new AguiError('AGUI_INVALID_EVENT', 'AG-UI returned invalid event JSON') }
        if (!event.type && frame.event) event.type = frame.event
        yield event
      }
    }
    for await (const wire of events()) {
      signal.throwIfAborted()
      const parsed = provider.parseEvent ? await provider.parseEvent(wire, context) : wire
      for (const event of Array.isArray(parsed) ? parsed : parsed ? [parsed] : []) {
        const type = event.type ?? ''
        const patch = { ...(event.threadId ? { threadId: event.threadId } : {}),
          ...(event.conversationId ? { conversationId: event.conversationId } : {}) }
        if (Object.keys(patch).some(key => continuation[key] !== patch[key])) await checkpoint(patch)
        if (type === 'RUN_ERROR') throw new AguiError(event.code ?? 'AGUI_RUN_ERROR', event.message ?? 'The remote Agent run failed', event.details)
        if (type === 'RUN_FINISHED') { terminal = true; finalUsage = usageOf(event.token_usage ?? event.usage) ?? finalUsage }
        const reasoning = type.startsWith('THINKING_TEXT_MESSAGE_') || type.startsWith('REASONING_MESSAGE_')
        const text = type.startsWith('TEXT_MESSAGE_')
        if (text || reasoning) {
          const kind = reasoning ? 'reasoning' : 'text'
          const id = event.messageId ?? (reasoning ? currentReasoning : currentText) ?? kind
          const key = `${kind}/${id}`
          if (!blocks.has(key)) blocks.set(key, index++)
          if (reasoning) currentReasoning = id; else currentText = id
          const delta = event.delta ?? event.content
          if ((type.endsWith('_CONTENT') || type.endsWith('_CHUNK')) && typeof delta === 'string' && delta)
            yield { type: reasoning ? 'reasoning-delta' : 'text-delta', index: blocks.get(key), text: delta }
          if (type.endsWith('_END')) { if (reasoning) currentReasoning = undefined; else currentText = undefined }
        }
        if (type.startsWith('TOOL_CALL_')) {
          const id = event.toolCallId ?? event.id
          if (!id) throw new AguiError('AGUI_TOOL_ID_MISSING', 'AG-UI tool event has no call id')
          const tool = tools.get(id) ?? { id: `${context.runId}/${id}`, kind: 'tool', title: event.toolCallName ?? event.name ?? 'Tool', status: 'running', detail: '' }
          if (type === 'TOOL_CALL_ARGS') tool.detail = bounded(tool.detail + (event.delta ?? ''))
          if (type === 'TOOL_CALL_END') tool.status = 'completed'
          if (type === 'TOOL_CALL_RESULT') { tool.status = event.error ? 'failed' : 'completed'; tool.detail = bounded(typeof event.content === 'string' ? event.content : JSON.stringify(event.content)) }
          tools.set(id, tool); report({ ...tool })
        }
        if (type === 'STEP_STARTED' || type === 'STEP_FINISHED') {
          const usage = usageOf(event.token_usage ?? event.usage)
          if (usage) {
            stepUsage.set(event.stepName ?? event.stepId ?? 'step', usage)
            yield { type: 'usage', usage: [...stepUsage.values()].reduce((sum, value) =>
              Object.fromEntries(Object.keys(value).map(key => [key, (sum[key] ?? 0) + value[key]])), {}) }
          }
        }
      }
      if (terminal && !provider.drainAfterDone) break
    }
    signal.throwIfAborted()
    if (!terminal) throw new AguiError('AGUI_STREAM_INTERRUPTED', 'AG-UI stream ended before completion was confirmed')
    const usage = finalUsage ?? (stepUsage.size ? [...stepUsage.values()].reduce((sum, value) =>
      Object.fromEntries(Object.keys(value).map(key => [key, (sum[key] ?? 0) + value[key]])), {}) : undefined)
    if (usage) yield { type: 'usage', usage }
    await checkpoint({ pending: false })
    yield { type: 'finish', reason: { kind: 'stop' } }
  } catch (error) { failed = true; throw error }
  finally {
    const interrupted = signal.aborted || (!terminal && !failed)
    lifetime.abort()
    for (const tool of tools.values()) if (tool.status === 'running') report({ ...tool, status: interrupted ? 'interrupted' : failed ? 'failed' : 'completed' })
  }
}
