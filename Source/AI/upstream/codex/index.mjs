import { createActivities } from './activities.mjs'
import { AppServer } from './app-server.mjs'
import { registerSettings } from './settings.mjs'
import { createCodexResetCredits } from './reset-credits.mjs'

export const name = 'heron-ai-codex-native'
export const inject = ['llm', 'agents', 'workingDirectory', 'attachments', 'approval', 'sandboxPolicy', 'agentSessionOptions', 'webServer', 'connection']
const provider = 'codex-native'
const approvalMethods = new Set(['item/commandExecution/requestApproval', 'item/fileChange/requestApproval'])

function clampPercent(value) {
  return typeof value === 'number' && Number.isFinite(value) ? Math.max(0, Math.min(100, value)) : null
}

function toIsoDate(value) {
  if (value === undefined || value === null || value === '') return null
  const numeric = Number(value)
  const ms = Number.isFinite(numeric) ? numeric * (numeric < 1e12 ? 1000 : 1) : Date.parse(value)
  return Number.isFinite(ms) && ms > 0 && ms <= 8.64e15 ? new Date(ms).toISOString() : null
}

function formatWindowLabel(minutes) {
  return minutes === 10080 ? '每周' : minutes === 300 ? '5h'
    : minutes && minutes % 1440 === 0 ? `${minutes / 1440}天`
    : minutes && minutes % 60 === 0 ? `${minutes / 60}h`
    : minutes ? `${minutes}m` : '额度'
}

function codexMetrics(reply) {
  const pools = Object.values(reply?.rateLimitsByLimitId ?? {}).filter(Boolean)
  if (reply?.rateLimits && !pools.some(pool => (pool.limitId ?? 'codex') === (reply.rateLimits.limitId ?? 'codex'))) {
    pools.unshift(reply.rateLimits)
  }
  return pools.flatMap(pool => [pool.primary, pool.secondary].flatMap(window => {
    const used = clampPercent(window?.usedPercent)
    if (used === null) return []
    return [{
      kind: 'percent',
      label: formatWindowLabel(window.windowDurationMins),
      group: !pool.limitId || pool.limitId.toLowerCase() === 'codex' ? '系统默认' : pool.limitName || pool.limitId,
      usedPercent: Math.round(used * 10) / 10,
      resetsAt: toIsoDate(window.resetsAt),
    }]
  }))
}

export function codexPermissions(resolved) {
  if (resolved?.mode === 'danger-full-access') return {
    sandbox: 'danger-full-access', approvalPolicy: 'never',
    sandboxPolicy: { type: 'dangerFullAccess' },
  }
  if (resolved?.mode === 'workspace-write') return {
    sandbox: 'workspace-write', approvalPolicy: 'on-request',
    sandboxPolicy: {
      type: 'workspaceWrite',
      writableRoots: [...new Set([resolved.workspaceRoot, ...(resolved.additionalWritableRoots ?? [])].filter(Boolean))],
    },
  }
  return { sandbox: 'read-only', approvalPolicy: 'never', sandboxPolicy: { type: 'readOnly' } }
}

function catalogEntry(model) {
  const tiers = model.serviceTiers?.length ? model.serviceTiers.map(tier => tier.id) : model.additionalSpeedTiers ?? []
  const fast = tiers.find(tier => typeof tier === 'string' && /^(fast|priority)$/i.test(tier))

  const reasoning = model.supportedReasoningEfforts?.map(effort => ({
    id: effort.reasoningEffort, name: effort.reasoningEffort, description: effort.description,
  })) ?? []
  return {
    provider, id: model.model, name: model.displayName,
    description: model.description,
    ...(fast && { fastServiceTier: fast }),
    inputModalities: (model.inputModalities ?? ['text']).filter(modality => modality === 'text' || modality === 'image'),
    ...(reasoning.length > 0 && { reasoning: { efforts: reasoning, defaultEffort: model.defaultReasoningEffort } }),
  }
}

function inbox() {
  const values = []
  let wake
  return {
    push(event) {
      values.push(event)
      wake?.()
    },
    async take() {
      if (!values.length) await new Promise(resolve => { wake = resolve })
      wake = undefined
      return values.shift()
    },
  }
}

function textContent(message) {
  return message.content.filter(block => block.type === 'text').map(block => block.text).join('\n')
}

const isChatInput = message => ['user', 'user-question-reply'].includes(message.source?.kind)

// Codex owns its own agent loop, so the leading system message is not part of the
// conversation input. It carries the Agent's persona and operating rules, which reach
// Codex only through the thread's developer instructions. Developer-role messages are
// DSH tool-declaration updates and stay out: Codex declares its own tools.
const MAX_INSTRUCTIONS = 256 * 1024

function systemInstructions(messages) {
  const text = messages
    .filter(message => message.role === 'system')
    .map(textContent)
    .filter(Boolean)
    .join('\n\n')
  return text ? text.slice(0, MAX_INSTRUCTIONS) : undefined
}

async function codexInput(ctx, messages, signal) {
  const result = []
  let prior = []
  function includePrior() {
    if (!prior.length) return
    result.push({ type: 'text', text: 'Earlier conversation from this workspace:\n' + prior.join('\n\n'), text_elements: [] })
    prior = []
  }
  for (const message of messages) {
    if (message.role === 'assistant') {
      const text = textContent(message)
      if (text) prior.push('Assistant: ' + text)
      continue
    }
    if (message.role !== 'user' || (message.source && !isChatInput(message))) continue
    includePrior()
    for (const block of message.content) {
      signal?.throwIfAborted()
      if (block.type === 'text' && block.text) {
        result.push({ type: 'text', text: block.text, text_elements: [] })
      } else if (block.type === 'image' && !block.offloaded) {
        const image = await ctx.attachments.readImage(block.attachment, signal)
        const url = 'data:' + image.ref.mediaType + ';base64,' + Buffer.from(image.data).toString('base64')
        result.push({ type: 'image', url })
      }
    }
  }
  includePrior()
  return result
}

export function apply(ctx) {
  let server
  let ready
  let cachedModels
  let closed = false
  const active = new Map()
  const conversations = new Map()
  const loaded = new Set()
  let login
  let loginFailure

  function releaseTurn(turn) {
    if (turn.releasing) return turn.releasing
    turn.lifetime.abort()
    turn.signal?.removeEventListener('abort', turn.abort)
    turn.releasing = (async () => {
      try {
        if (turn.id && turn.completed !== turn.id) {
          await turn.client.request('turn/interrupt', { threadId: turn.threadId, turnId: turn.id })
        }
      } catch {
        // A disconnected or already completed turn has no input to leave running.
      } finally {
        if (active.get(turn.threadId) === turn) active.delete(turn.threadId)
        if (conversations.get(turn.sessionId) === turn) conversations.delete(turn.sessionId)
        turn.activities.interrupt()
      }
    })()
    return turn.releasing
  }

  function requestSteering(turn) {
    if (turn.lifetime.signal.aborted || turn.steerQueued) return
    if (!turn.agent.inbox.nextStep.some(isChatInput)) return
    turn.steerQueued = true
    turn.events.push({ steer: true })
  }

  ctx.on('agent/inbox/inserted', ({ agent, message }) => {
    if (!isChatInput(message)) return
    const turn = conversations.get(agent.session.id)
    if (turn?.agent === agent) queueMicrotask(() => requestSteering(turn))
  })
  async function handleRequest(client, { id, method, params }) {
    const turn = active.get(params?.threadId)
    if (!turn?.agent || (params.turnId && turn.id && params.turnId !== turn.id)) {
      client.unsupported(id)
      return
    }
    if (method === 'item/tool/requestUserInput') {
      const questions = ctx.get('userQuestions')
      if (!questions) return client.unsupported(id)
      try {
        const answer = await questions.ask({ agent: turn.agent, signal: turn.lifetime.signal, questions: params.questions })
        if (!turn.lifetime.signal.aborted) client.reply(id, {
          answers: Object.fromEntries(answer.answers.map(item => [item.id, {
            answers: [...item.selected, ...(item.custom ? [item.custom] : [])],
          }])),
        })
      } catch {
        if (!turn.lifetime.signal.aborted) client.reject(id, 'User interaction failed')
      }
      return
    }
    if (!approvalMethods.has(method)) return client.unsupported(id)
    turn.activities.wait(params.itemId, method.includes('commandExecution') ? 'command' : 'file', params.command ?? params.reason ?? params.grantRoot ?? '等待批准')
    let decision = 'decline'
    try {
      const reason = [params.command, params.reason, params.cwd ?? params.grantRoot].filter(Boolean).join('\n')
      const outcome = await ctx.approval.request({
        agent: turn.agent,
        toolName: method.includes('commandExecution') ? 'Codex command' : 'Codex file change',
        reason: reason || 'Codex 请求执行需要批准的操作。',
        signal: turn.lifetime.signal,
      })
      if (outcome === 'allowed-once') decision = 'accept'
    } catch (error) {
      ctx.logger.warn('Codex approval failed: %s', String(error?.name ?? 'Error'))
    }
    if (!turn.lifetime.signal.aborted) {
      client.reply(id, { decision })
      turn.activities.decision(params.itemId, decision === 'accept')
    }
  }

  function connect() {
    if (closed) throw Error('原生 Codex 插件已停止')
    if (ready) return ready
    const connecting = (async () => {
      let client
      client = await AppServer.create({
        onRequest: request => {
          void handleRequest(client, request).catch(() => {})
        },
        onNotification: (method, params) => {
          if (method === 'account/login/completed') { login = undefined; loginFailure = params.success ? undefined : (params.error ?? '登录未完成'); cachedModels = undefined; ctx.emit('llm/models-updated', provider) }
          if (method === 'account/updated') { cachedModels = undefined; ctx.emit('llm/models-updated', provider) }
          const turn = active.get(params?.threadId)
          if (!turn || turn.client !== client) return
          if (method === 'turn/completed' && (!turn.id || params.turn.id === turn.id)) turn.completed = params.turn.id
          turn.events.push({ method, params })
        },
        onClose: error => {
          if (server !== client) return
          server = undefined
          ready = undefined
          cachedModels = undefined
          loaded.clear()
          login = undefined
          for (const turn of active.values()) if (turn.client === client) turn.events.push({ error: Error('Codex 连接已断开，本轮结果未确认。下次发送将续接原线程，不会重发旧消息。', { cause: error }) })
        },
      })
      server = client
      try {
        if (closed) throw Error('原生 Codex 插件已停止')
        await client.initialize()
        return client
      } catch (error) {
        client.close()
        throw error
      }
    })()
    ready = connecting
    connecting.catch(() => { if (ready === connecting) ready = undefined })
    return connecting
  }

  async function readModels() {
    let client
    try { client = await connect() }
    catch (error) {
      if (error.code === 'CODEX_CLI_MISSING') return []
      throw error
    }
    if (cachedModels?.client === client && Date.now() < cachedModels.expires) return cachedModels.promise
    const promise = (async () => {
      const { account } = await client.request('account/read', { refreshToken: false })
      if (account?.type !== 'chatgpt') return []
      const models = []
      let cursor = null
      do {
        const result = await client.request('model/list', { cursor, limit: 100 })
        models.push(...result.data.filter(model => !model.hidden).map(catalogEntry))
        cursor = result.nextCursor
      } while (cursor)
      return models
    })()
    const cache = { client, promise, expires: Date.now() + 5 * 60_000 }
    cachedModels = cache
    try { return await promise }
    catch (error) {
      if (cachedModels === cache) cachedModels = undefined
      throw error
    }
  }

  async function startTurn({ options, agent, settings, input, priorThread }) {
    const { signal, sessionId } = options
    const { cwd, permissions, effort, model, fast, instructions } = settings
    const { sandbox, sandboxPolicy, approvalPolicy } = permissions
    const threadPolicy = { sandbox, approvalPolicy, approvalsReviewer: 'user' }
    const client = await connect()
    signal?.throwIfAborted()
    let threadId = priorThread
    if (!priorThread) {
      const { thread } = await client.request('thread/start', {
        cwd, ...threadPolicy, ...(instructions ? { developerInstructions: instructions } : {}),
      })
      threadId = thread.id
    } else if (!loaded.has(priorThread)) {
      // A resumed thread keeps the instructions it started with. Re-send the current
      // Agent's rules because a child session may reuse the same Codex thread id.
      try { await client.request('thread/resume', { threadId: priorThread, cwd, excludeTurns: true, ...threadPolicy,
        ...(instructions ? { developerInstructions: instructions } : {}) }) }
      catch (error) { throw Error('Codex 原线程续接失败，请重试或新建会话。原线程与历史记录已保留。', { cause: error }) }
    }
    loaded.add(threadId)
    signal?.throwIfAborted()
    if (active.has(threadId)) throw Error('该 Codex 会话还有一轮正在运行')

    const events = inbox()
    const lifetime = new AbortController()
    const turn = { events, lifetime, agent, sessionId, settings, client, signal, threadId, streamedItems: new Set(), admitSteering: options.admitSteering,
      activities: createActivities(options.reportActivity, threadId), checkpoint: options.checkpoint }
    const abort = () => {
      lifetime.abort(signal?.reason)
      events.push({ aborted: true })
    }
    turn.abort = abort
    active.set(threadId, turn)
    conversations.set(sessionId, turn)
    signal?.addEventListener('abort', abort, { once: true })
    try {
      const catalog = (await readModels()).find(entry => entry.id === model)
      const fastTier = catalog?.fastServiceTier
      const serviceTier = fastTier ? (fast ? fastTier : 'default') : undefined
      signal?.throwIfAborted()
      await options.checkpoint(threadId, true)
      const result = await client.request('turn/start', {
        threadId, model, input, sandboxPolicy, approvalPolicy,
        ...(serviceTier && { serviceTier }),
        ...(effort && { effort }),
      })
      turn.id = result.turn.id
      await options.checkpoint(threadId, false)
      signal?.throwIfAborted()
      return turn
    } catch (error) {
      await releaseTurn(turn)
      throw error
    }
  }

  async function* readTurn(turn, allocateBlock) {
    const blocks = new Map()
    requestSteering(turn)

    function* delta(key, type, text) {
      if (!text) return
      let block = blocks.get(key)
      if (!block) {
        block = { index: allocateBlock(), type, text: '' }
        blocks.set(key, block)
        yield { type: 'block-start', index: block.index, blockType: type }
      }
      turn.streamedItems.add(key)
      block.text += text
      yield { type: type === 'text' ? 'text-delta' : 'reasoning-delta', index: block.index, text }
    }

    function* end(key) {
      const block = blocks.get(key)
      if (!block) return
      blocks.delete(key)
      yield { type: 'block-end', index: block.index, block: { type: block.type, text: block.text } }
    }

    for (;;) {
      const event = await turn.events.take()
      turn.signal?.throwIfAborted()
      if (event.error) { turn.activities.disconnected(event.error.message); throw event.error }
      if (event.serverIdle) break
      if (event.steer) {
        if (turn.completed === turn.id) { turn.steerQueued = false; continue }
        for (const key of blocks.keys()) yield* end(key)
        const messages = await turn.admitSteering()
        turn.steerQueued = false
        const input = await codexInput(ctx, messages, turn.signal)
        if (messages.length) await turn.checkpointInput(messages)
        if (!input.length) continue
        try {
          const receipt = await turn.client.request('turn/steer', { threadId: turn.threadId, expectedTurnId: turn.id, input })
          if (receipt?.turnId !== turn.id) throw Error('Codex 未确认插话对应的回合')
          await turn.checkpoint(turn.threadId, false)
          requestSteering(turn)
        } catch (error) {
          // Only explicit non-admission permits a new turn. An uncertain receipt is never resent.
          if (!/^no active turn to steer[.!]?$/i.test(error.message)) throw error
          turn.completed = turn.id
          turn.pendingInput = input
          turn.events.push({ serverIdle: true })
        }
        continue
      }
      const { method, params } = event
      if (params?.turnId && params.turnId !== turn.id) continue
      turn.activities.notification(method, params)
      if (method === 'item/agentMessage/delta') {
        yield* delta(params.itemId, 'text', params.delta)
      } else if (method === 'item/reasoning/summaryTextDelta') {
        yield* delta(params.itemId, 'reasoning', params.delta)
      } else if (method === 'item/completed') {
        const item = params.item
        if (!turn.streamedItems.has(item.id)) {
          if (item.type === 'agentMessage') yield* delta(item.id, 'text', item.text)
          if (item.type === 'reasoning') {
            yield* delta(item.id, 'reasoning', item.summary?.join('\n').trim() || 'Codex 未提供推理摘要')
          }
        }
        turn.streamedItems.delete(item.id)
        yield* end(item.id)
      } else if (method === 'thread/tokenUsage/updated') {
        turn.usage = params.tokenUsage?.last
      } else if (method === 'turn/completed' && params.turn.id === turn.id) {
        if (params.turn.status !== 'completed') throw Error(params.turn.error?.message ?? 'Codex 提前结束了本轮')
        break
      }
    }
    for (const key of blocks.keys()) yield* end(key)
  }

  async function* runTurn(options) {
    const { signal, sessionId, messages, agent } = options
    signal?.throwIfAborted()
    const cwd = ctx.workingDirectory.get(agent.session) ?? agent.session.header.cwd
    const settings = {
      cwd, model: options.model, effort: options.reasoningEffort, fast: (await ctx.agentSessionOptions.snapshot(sessionId, provider, options.model)).serviceTier === true,
      permissions: codexPermissions(ctx.sandboxPolicy.resolve({ session: agent.session })),
      instructions: systemInstructions(messages),
    }
    let previous = messages.findLastIndex(message => {
      const marker = message.source?.replayState?.response
      return message.role === 'assistant' && message.source?.provider === provider
        && marker?.sessionId === sessionId && marker?.cwd === cwd && typeof marker.threadId === 'string'
    })
    const saved = await ctx.agentSessionOptions.state(sessionId, provider)
    if (saved && saved.cwd !== cwd) previous = -1
    const binding = saved?.cwd === cwd && typeof saved.threadId === 'string' ? saved : undefined
    const priorThread = binding?.threadId ?? (previous < 0 ? undefined : messages[previous].source.replayState.response.threadId)
    const sent = binding?.lastInputId ? messages.findLastIndex(message => message.id === binding.lastInputId) : -1
    const input = await codexInput(ctx, messages.slice(Math.max(previous, sent) + 1), signal)
    let lastInputId = messages.findLast(message => message.role === 'user' && isChatInput(message))?.id
    options.checkpoint = (threadId, pending) => ctx.agentSessionOptions.checkpoint(sessionId, provider,
      { cwd, threadId, pending, ...(lastInputId ? { lastInputId } : {}) })
    if (!input.length) throw Error('当前对话没有可发给 Codex 的消息')
    let turn
    let nextBlock = 0
    let usage
    try {
      turn = await startTurn({ options, agent, settings, input, priorThread })
      if (saved && saved.cwd !== cwd) options.reportActivity({ id: 'cwd-change', kind: 'connection', status: 'completed', title: '工作目录已变化，已为当前目录建立新线程' })
      if (binding?.pending) options.reportActivity({ id: 'resume', kind: 'connection', status: 'completed', title: '上次请求确认丢失，续接原线程，不重发旧消息' })
      const checkpointInput = async messages => {
        lastInputId = messages.findLast(message => message.role === 'user' && isChatInput(message))?.id ?? lastInputId
        await options.checkpoint(turn.threadId, true)
      }
      turn.checkpointInput = checkpointInput
      for (;;) {
        yield* readTurn(turn, () => nextBlock++)
        if (turn.usage) {
          usage ??= { inputTokens: 0, cachedInputTokens: 0, outputTokens: 0, totalTokens: 0 }
          for (const key of Object.keys(usage)) usage[key] += turn.usage[key]
        }
        if (!turn.pendingInput) break
        const pendingInput = turn.pendingInput
        const threadId = turn.threadId
        await releaseTurn(turn)
        turn = await startTurn({ options, agent, settings, input: pendingInput, priorThread: threadId })
        turn.checkpointInput = checkpointInput
      }
      if (usage) yield { type: 'usage', usage: {
        inputTokens: Math.max(0, usage.inputTokens - usage.cachedInputTokens),
        cacheReadTokens: usage.cachedInputTokens, outputTokens: usage.outputTokens, totalTokens: usage.totalTokens,
      } }
      yield { type: 'finish', reason: { kind: 'stop' },
        replayState: { response: { sessionId, cwd, threadId: turn.threadId } },
      }
    } finally {
      if (turn) await releaseTurn(turn)
    }
  }

  const catalog = {
    providerInfo(id) { return { id, name: 'Codex · ChatGPT' } },
    listModels() { return readModels() },
    async resolveModel(_provider, model, signal) {
      const entry = (await readModels()).find(entry => entry.id === model)
      signal?.throwIfAborted()
      if (!entry) throw Error('该模型不在当前 ChatGPT 账号的 Codex 模型目录中')
      return entry
    },
  }
  const driver = {
    protocol: 'codex-app-server',
    async sessionOptions(model) {
      const entry = (await readModels()).find(entry => entry.id === model)
      return entry?.fastServiceTier ? [{ id: 'serviceTier', label: 'Fast', kind: 'toggle', default: false, icon: 'lightning' }] : []
    },
    run({ agent, request, admitSteering, reportActivity }) {
      return runTurn({ ...request, sessionId: agent.session.id, agent, admitSteering, reportActivity })
    },
  }

  ctx.on('llm/models-updated', id => { if (id === provider) cachedModels = undefined })
  const resetCredits = createCodexResetCredits()
  registerSettings(ctx, {
    async status() {
      const client = await connect()
      const { account } = await client.request('account/read', { refreshToken: false })
      const limits = account?.type === 'chatgpt' ? await client.request('account/rateLimits/read') : undefined
      return { account: account ? { type: account.type, email: account.email, plan: account.planType } : null,
        login, loginFailure, metrics: limits ? codexMetrics(limits) : [],
        resetCredits: limits ? await resetCredits.read(limits?.rateLimits?.rateLimitResetCredits ?? limits?.rateLimitResetCredits) : undefined }
    },
    async login() {
      const client = await connect()
      if (!login) login = await client.request('account/login/start', { type: 'chatgpt' })
      loginFailure = undefined
      return login
    },
    async cancelLogin() {
      if (login?.loginId) await (await connect()).request('account/login/cancel', { loginId: login.loginId })
      login = undefined
    },
    async logout() {
      if (active.size) throw Error('请先停止正在运行的 Codex 会话再退出账号')
      await (await connect()).request('account/logout')
      cachedModels = undefined; loaded.clear(); login = undefined
      ctx.emit('llm/models-updated', provider)
    },
    async refresh() { cachedModels = undefined; const models = await readModels(); ctx.emit('llm/models-updated', provider); return { count: models.length } },
    async reset(requestId) { return resetCredits.redeem(requestId) },
  })
  ctx.inject(['quota'], quotaCtx => quotaCtx.effect(() => quotaCtx.quota.registerProvider({
    id: 'codex',
    name: 'Codex',
    icon: 'codex',
    order: 20,
    async redeemReset(requestId) {
      const { account } = await (await connect()).request('account/read', { refreshToken: false })
      if (account?.type !== 'chatgpt') throw new Error('请先登录 Codex ChatGPT 账号')
      return resetCredits.redeem(requestId)
    },
    async read() {
      let client
      try {
        client = await connect()
      } catch {
        return { state: 'unavailable', note: '未检测到本机 Codex CLI，安装并执行 codex login 后可自动接入' }
      }
      const { account } = await client.request('account/read', { refreshToken: false })
      if (account?.type !== 'chatgpt') {
        return { state: 'unavailable', note: '请在设置 → Agent 工具 中登录 ChatGPT 订阅账号' }
      }
      const limits = await client.request('account/rateLimits/read')
      const metrics = codexMetrics(limits)
      const resetsAt = metrics.map(m => m.resetsAt).filter(Boolean).sort()[0] ?? null
      const plan = typeof account.planType === 'string' && account.planType
        ? account.planType[0].toUpperCase() + account.planType.slice(1)
        : undefined
      const credits = await resetCredits.read(limits?.rateLimits?.rateLimitResetCredits ?? limits?.rateLimitResetCredits)
      return { state: 'ready', plan, resetsAt, metrics, resetCredits: credits }
    },
  })))

  ctx.effect(() => ctx.llm.registerAgentCatalog([provider], catalog))
  ctx.effect(() => ctx.agents.registerProtocol(provider, driver))
  ctx.effect(() => async () => {
    closed = true
    const turns = [...active.values()]
    for (const turn of turns) turn.agent.cancel({ kind: 'hook', reason: 'Codex protocol unloaded' }, { keepInbox: true })
    await Promise.allSettled(turns.map(releaseTurn))
    server?.close()
  })
}
