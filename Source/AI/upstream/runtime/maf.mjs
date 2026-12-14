import { spawn } from 'node:child_process'
import { createHash, randomUUID } from 'node:crypto'
import { createInterface } from 'node:readline'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { BlockAssembler, createAssistantMessage, createSystemMessage, createToolResultMessage, LlmError } from '@deepseek-ai/dsh-llm'
import { webModel } from './maf-provider.mjs'
import { openTools } from './maf-tools.mjs'

export const name = 'heron-ai-maf'
export const inject = ['agents', 'llm', 'tools', 'heronAiAcp']

const runtime = fileURLToPath(new URL('../maf/Heron.AI.MAF.dll', import.meta.url))
const textOf = message => message.content.filter(b => b.type === 'text').map(b => b.text).join('\n')

export function apply(ctx) {
  const routes = new Map()
  const driver = { protocol: 'maf', supportsSteering: true, run: turn => runTurn(ctx, turn) }
  // External catalogs register their own protocol in the same tick as their catalog.
  // Reconcile after both registrations have finished, including on profile reload.
  let disposed = false
  function sync() {
    if (disposed) return
    const providers = new Set(ctx.llm.listProviders().map(p => p.id))
    for (const [id, release] of routes) if (!providers.has(id)) {
      routes.delete(id)
      release()
    }
    for (const id of providers) if (!ctx.agents.protocolFor(id))
      routes.set(id, ctx.agents.registerProtocol(id, driver))
  }
  ctx.on('llm/adapters-updated', () => queueMicrotask(sync))
  ctx.effect(() => {
    queueMicrotask(sync)
    return () => {
      disposed = true
      for (const release of routes.values()) release()
      routes.clear()
    }
  }, 'maf: native agent runtime')
}

// The SDK drives all model/tool iterations. Keep native message identities, multimodal
// attachments and provider-specific reasoning replay envelopes on the Node side.
async function complete(ctx, request, scopes, data, send, account) {
  const { provider, model, signal, toolHistory, ...controls } = request
  // MAF chooses the retained window. Restore only those native blocks, including
  // provider-specific reasoning replay, whose references survived reduction.
  let replies = scopes.get(data.scope)
  if (!replies) {
    replies = new Map()
    scopes.set(data.scope, replies)
    for (const message of data.previous ?? []) {
      for (const call of message.content.filter(b => b.type === 'tool-call')) replies.set(call.id, message)
    }
  }
  const history = [createSystemMessage(data.instructions)]
  for (const item of data.history) {
    if (item.source != null) {
      const original = request.messages[item.source]
      if (!original) throw Error('Missing host message')
      history.push(original)
    } else if (item.call) {
      const message = replies.get(item.call)
      if (!message) throw Error('Missing assistant reply for ' + item.call)
      history.push(message)
    } else if (item.role === 'tool') {
      for (const id of item.results) {
        const result = data.results.findLast(r => r.callId === id)
        if (!result) throw Error('Missing tool result for ' + id)
        const text = typeof result.result === 'string' ? result.result : JSON.stringify(result.result ?? 'Tool failed')
        history.push(createToolResultMessage({ callId: id, content: [{ type: 'text', text }], isError: result.error }))
      }
    } else if (item.text) {
      const content = [{ type: 'text', text: item.text }]
      history.push(item.role === 'assistant'
        ? createAssistantMessage({ source: { provider, model }, content })
        : { role: item.role, content })
    }
  }
  const stream = new BlockAssembler()
  let streamed = false
  const options = { ...controls, provider, model, signal, messages: [...history], tools: data.tools ?? [] }
  if (Number.isSafeInteger(data.maxOutputTokens) && data.maxOutputTokens > 0 && (controls.maxTokens == null || data.maxOutputTokens < controls.maxTokens))
    options.maxTokens = data.maxOutputTokens
  for await (const chunk of ctx.llm.stream(options)) {
    signal.throwIfAborted()
    stream.push(chunk)
    if (chunk.type === 'text-delta') {
      send({ text: chunk.text })
      streamed = true
    }
  }
  if (stream.finish.failure) throw LlmError.fromFailure(stream.finish.failure)
  const message = stream.message({ provider, model, replayState: stream.replayState })
  for (const call of message.content.filter(b => b.type === 'tool-call')) replies.set(call.id, message)
  if (!streamed && textOf(message)) send({ text: textOf(message) })
  if (stream.usage) account(stream.usage)
  send({ done: true, reason: stream.finish.kind, usage: stream.usage, reply: message,
    calls: message.content.filter(b => b.type === 'tool-call') })
}

export async function* runTurn(ctx, turn) {
  const { reportActivity } = turn
  const shutdown = new AbortController()
  const signal = AbortSignal.any([turn.request.signal, shutdown.signal])
  const request = { ...turn.request, messages: [...turn.request.messages], signal }
  signal.throwIfAborted()
  const native = await openTools(ctx, { ...turn, request })
  const scopes = new Map(), pending = new Set(), usage = {}
  const account = value => {
    for (const [key, count] of Object.entries(value)) if (typeof count === 'number') usage[key] = (usage[key] ?? 0) + count
  }
  const child = spawn('dotnet', [runtime], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] })
  const exit = new Promise(resolve => {
    child.once('error', error => resolve({ error }))
    child.once('close', code => resolve({ code }))
  })
  // EOF cancels the whole managed turn, including any live graph children.
  let deadline
  const stop = () => {
    if (deadline || child.exitCode != null || child.signalCode != null) return
    deadline = setTimeout(() => child.kill(), 2000)
    child.stdin.end()
  }
  signal.addEventListener('abort', stop, { once: true })
  child.stdin.on('error', stop)
  child.stderr.resume()
  const write = frame => { if (child.stdin.writable) child.stdin.write(JSON.stringify(frame) + '\n') }
  const lines = createInterface({ input: child.stdout, crlfDelay: Infinity })
  const active = new Map()
  const activity = (id, { parentId, title, status, detail }) => {
    // DSH persists the ID as an opaque string. Encode the link in that field
    // so replay uses the same parent without widening the session schema.
    const key = 'heron-maf:' + JSON.stringify([id, parentId ?? null])
    const row = { id: key, kind: 'tool', title, status }
    if (status === 'running' || status === 'waiting') active.set(key, row)
    else active.delete(key)
    if (parentId && status === 'completed' && typeof detail === 'string')
      row.detail = detail.length > 65536 ? detail.slice(0, 65535) + '…' : detail
    reportActivity(row)
  }
  let done = false
  try {
    signal.throwIfAborted()
    const prompt = request.messages.findLast(m => m.role === 'user' && m.source?.kind !== 'runtime-context')
    const web = await webModel(ctx, request, turn.agent, native.tools)
    const project = (message, source) => ({ source, role: message.role, text: textOf(message) || '[attachment]' })
    web.messages = request.messages.map(project).filter(({ source }) => request.messages[source].source?.kind !== 'tool-registry')
    signal.throwIfAborted()
    write({ web, provider: request.provider, model: request.model, prompt: prompt && textOf(prompt) || '[attachment]', tools: native.tools,
      sessionId: turn.agent?.session?.id || request.sessionId || randomUUID(), turnId: prompt?.id || randomUUID(),
      promptHash: createHash('sha256').update(JSON.stringify(prompt?.content ?? [])).digest('hex'),
      orchestrate: ctx.heronAiAcp.options.allowAgentOrchestration !== false,
      state: path.join(ctx.heronAiAcp.options.stateDir, 'maf') })
    for await (const line of lines) {
      signal.throwIfAborted()
      const { kind, id, data, ...frame } = JSON.parse(line)
      if (kind === 'text') yield { type: 'text-delta', index: 0, text: frame.text }
      else if (kind === 'activity') activity(id, frame)
      else if (kind === 'usage') account(frame.usage)
      else if (kind === 'steering') {
        const next = turn.agent.inbox.nextStep
        // Native text transport cannot claim an attachment. Leave that input in the host queue.
        const supported = !web.endpoint || next.every(m => m.content.every(b => b.type === 'text'))
        const messages = supported && next.length ? await turn.admitSteering() : []
        write({ id, done: true, messages: messages.map(m => project(m, request.messages.push(m) - 1)) })
      } else if (kind === 'tools') {
        write({ id, done: true, tools: await native.refresh() })
      } else if (kind === 'servers') {
        // Apply the same reserved endpoint and product rules before opening any connection.
        const integration = ctx.get('mcpManagerIntegration')
        const existing = new Set(ctx.get('mcpManager')?.servers().map(s => s.serverName))
        const names = data.filter(entry => !existing.has(entry.serverName)
          && integration?.isAvailable(entry) && integration.isEnabled(entry)).map(s => s.serverName)
        write({ id, done: true, names })
      } else if (kind === 'approval') {
        const outcome = await ctx.get('approval')?.request({
          agent: turn.agent, toolName: data.name, callId: data.callId, signal,
          reason: data.name + ' ' + JSON.stringify(data.arguments),
        })
        write({ id, done: true, approved: outcome === 'allowed-once' })
      } else if (kind === 'done') done = true
      else if (kind === 'error') throw Error(frame.message)
      else if (kind === 'model' || kind === 'tool') {
        const send = reply => write({ id, ...reply })
        const task = (kind === 'model'
          ? complete(ctx, request, scopes, data, send, account)
          : native.invoke(data).then(result => send({ done: true, ...result })))
          .catch(error => send({ error: error.message }))
          .finally(() => pending.delete(task))
        pending.add(task)
      } else throw Error('Unexpected MAF runtime frame')
    }
    const result = await exit
    signal.throwIfAborted()
    if (result.error) throw result.error
    if (!done || result.code !== 0) throw Error('MAF Harness exited without completing the turn (' + result.code + ')')
    if (Object.keys(usage).length) yield { type: 'usage', usage }
    yield { type: 'finish', reason: { kind: 'stop' } }
  } finally {
    signal.removeEventListener('abort', stop)
    shutdown.abort()
    stop()
    await exit
    clearTimeout(deadline)
    await Promise.allSettled(pending)
    native.dispose()
    for (const row of active.values())
      reportActivity({ ...row, status: turn.request.signal.aborted ? 'interrupted' : 'failed' })
  }
}
