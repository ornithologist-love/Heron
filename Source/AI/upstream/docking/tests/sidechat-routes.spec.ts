// Anchor: docs/host-contracts.md
import { describe, expect, it, vi } from 'vitest'
import { resolve } from 'node:path'
import { Service } from '@deepseek-ai/cordis'
import WorkingDirectoryService from '@deepseek-ai/dsh-working-directory'
import { Session, SessionLogOffset, SESSION_FORMAT_VERSION } from '@deepseek-ai/dsh-session'
import type { SessionEvent, SessionHeader, SessionId } from '@deepseek-ai/dsh-session'
import { SUBAGENT_DESCRIPTOR_VERSION } from '@deepseek-ai/dsh-subagent'
import { buildSidechatApi } from '../src/sidechat-routes.ts'
import { SidebarError } from '../src/wire.ts'
import { buildSidechatInheritance, SIDE_BOUNDARY_PROMPT, SIDE_INJECTION_SOURCE_KIND, SIDE_NEW_THREAD_TITLE, sideLabel } from '../src/sidechat-core.ts'
import type { Context } from '../src/context-types.ts'

/** A fake live agent (inject/followup/cancel/inbox spied). */
function agent(id: string, over: {
  events?: unknown[]
  header?: Record<string, unknown>
  provider?: string
  model?: string
  reasoningEffort?: string
  inheritedEventCount?: number
  nextTurn?: unknown[]
  nextStep?: unknown[]
} = {}) {
  const inbox = {
    nextTurn: over.nextTurn ?? [] as unknown[],
    nextStep: over.nextStep ?? [] as unknown[],
    clear: vi.fn(),
    remove: vi.fn((_id: string) => true),
  }
  return {
    id,
    status: 'idle' as const,
    options: {
      provider: over.provider ?? 'test',
      model: over.model ?? 'model-x',
      ...(over.reasoningEffort !== undefined ? { reasoningEffort: over.reasoningEffort } : {}),
    },
    // DSH 0.2.2 moved the model seam onto the agent itself (`agent.model`),
    // so the fake records the selections the plugin applies instead of the
    // waterfall listeners the old installable ref registered.
    model: { current: vi.fn(() => undefined), select: vi.fn() },
    ctx: { on: vi.fn((_event: string, _listener: unknown) => () => {}) },
    session: {
      id,
      header: { cwd: '/p', delegationDepth: 0, agentPreset: 'preset-a', ...over.header },
      inheritedEventCount: over.inheritedEventCount ?? 0,
      snapshotEvents: () => over.events ?? [],
      append: vi.fn((_type: string, _data: unknown) => ({ type: _type, seq: 0, time: 0, data: _data })),
    },
    inject: vi.fn(),
    followup: vi.fn(),
    cancel: vi.fn(),
    inbox,
  }
}

type AgentLike = ReturnType<typeof agent>
type Handle = { agent: AgentLike; dispose: () => Promise<void> }

/** The standard services the happy paths need. */
function happyServices(parent: AgentLike | undefined, child: AgentLike) {
  const create = vi.fn(async (_options: unknown): Promise<Handle> => ({
    agent: child,
    dispose: vi.fn(async () => {}),
  }))
  const get = vi.fn((id: unknown) => (id === child.id ? child : parent))
  const rename = vi.fn((_session: unknown, _title: string) => ({ title: 'x', eventSeq: 1 }))
  const resolve = vi.fn(async (_id?: string) => ({ id: 'preset-a' }))
  const mount = vi.fn(async () => {})
  /** The 0.1.5 persistence face: open(id, 'read') -> handle.read() -> close(). */
  const open = vi.fn(async (_id?: string): Promise<{
    header: { agentPreset?: string; cwd?: string }
    inheritedEventCount: number
    read: () => Promise<{ events: unknown[] }>
    close: () => Promise<void>
  }> => ({
    header: { agentPreset: 'preset-a' },
    inheritedEventCount: 0,
    read: async () => ({ events: [] }),
    close: async () => {},
  }))
  return {
    agents: { get, create },
    agentPresets: { resolve, mount },
    sessionTitle: { rename },
    sessionPersistence: { open },
    create,
    get,
    rename,
    mount,
    open,
  }
}

/** A context serving the optional services the routes read via ctx.get. */
function ctxWith(services: {
  agents?: unknown
  agentPresets?: unknown
  sessionTitle?: unknown
  sessionPersistence?: unknown
  llm?: unknown
  sessionController?: unknown
  workingDirectory?: unknown
}): Context {
  const table: Record<string, unknown> = {
    ...(services.workingDirectory === undefined ? {} : { workingDirectory: services.workingDirectory }),
    ...(services.agents === undefined ? {} : { agents: services.agents }),
    ...(services.agentPresets === undefined ? {} : { agentPresets: services.agentPresets }),
    ...(services.sessionTitle === undefined ? {} : { sessionTitle: services.sessionTitle }),
    ...(services.sessionPersistence === undefined ? {} : { sessionPersistence: services.sessionPersistence }),
    ...(services.llm === undefined ? {} : { llm: services.llm }),
    ...(services.sessionController === undefined ? {} : { sessionController: services.sessionController }),
  }
  return {
    get: (key: string) => table[key],
    on: () => () => {},
    effect: (setup: () => () => void) => setup(),
  } as unknown as Context
}

function ev(type: string, seq: number, data: Record<string, unknown> = {}): { type: string; seq: number; time: number; data: Record<string, unknown>; surfaceOp?: string } {
  const event = { type, seq, time: seq * 1000, data }
  if (type === 'user/message' || type === 'assistant/message' || type === 'tool/result') {
    return { ...event, surfaceOp: 'append' }
  }
  return event
}

describe('sidechat.start', () => {
  it('creates a sidechat at the parent HEADER cwd (the workspace path), while the seed stamp keeps the live cwd', async () => {
    const parent = agent('parent')
    const services = happyServices(parent, agent('child'))
    const get = vi.fn((session: unknown) => {
      expect(session).toBe(parent.session)
      return '/current-execution-directory'
    })
    const api = buildSidechatApi(ctxWith({ ...services, workingDirectory: { get } }))
    await api['sidechat.start']({ sessionId: 'parent', question: 'current project' })
    // The Host attaches a session to the workspace its HEADER cwd names
    // (packages/workspace/workspace/src/entity.ts:136), so a live cwd that had
    // `cd`-ed elsewhere must not become meta.cwd: it made the fork fail with
    // session/workspace-attach-failed. The live cwd still reaches the child
    // through the seeded working-directory/change stamp.
    expect(services.create.mock.calls[0]![0]).toMatchObject({ meta: { cwd: '/p' } })
    expect(get).toHaveBeenCalledOnce()
  })

  it('installs the model-switch listener in the create setup (#1134)', async () => {
    // 0.2.2 kept the `[model changed: …]` notice in `installModelSelection`'s
    // `agent/pre-step` listener even though routing moved onto `AgentModel`.
    // The host installs it in every setup; a side thread that skips it leaves
    // the next model unaware that the turns above used another route.
    const services = happyServices(agent('parent'), agent('child'))
    const api = buildSidechatApi(ctxWith(services))
    await api['sidechat.start']({ sessionId: 'parent', question: 'q' })
    const createSetup = (services.create.mock.calls[0] as unknown as [
      { setup: (ctx: unknown) => Promise<void> },
    ])[0].setup
    const on = vi.fn((_event: string) => () => {})
    await createSetup({ on })
    expect(on.mock.calls.filter(([type]) => type === 'agent/pre-step')).toHaveLength(1)

  })

  it('stamps current cwd after a truncated seed so the real working-directory projection cannot restore an older cwd', async () => {
    const original = resolve('/original-project')
    const previous = resolve('/previous-execution')
    const current = resolve('/current-execution')
    const parent = agent('parent', {
      header: { cwd: original },
      events: [
        ev('working-directory/change', 0, { cwd: previous }),
        ev('turn/start', 1, { turn: 1 }),
        ev('step/start', 2, { turn: 1, step: 1 }),
        ev('working-directory/change', 3, { cwd: current }),
        ev('tool/call', 4, { turn: 1, step: 1, callId: 'pending', name: 'bash', arguments: '{}' }),
      ],
    })
    type DirectoryProjection = {
      init(header: { cwd?: string }): string | null
      apply(state: string | null, event: SessionEvent): string | null
    }
    let registered: DirectoryProjection | undefined
    /** Fold one session's log through the captured unit — what the registry's
     *  reader evaluates for this projection key. */
    const stateOf = (session: { header: { cwd?: string }; snapshotEvents(): SessionEvent[] }): string | null => {
      if (registered === undefined) throw new Error('working-directory unit not registered')
      return session.snapshotEvents().reduce((cwd, event) => registered!.apply(cwd, event), registered.init(session.header))
    }
    // Capture the REAL host unit. These context seams do not run system-prompt
    // assembly, fs checks, or notices. DSH 0.2.2 moved that registration into
    // the service's cordis init and reads the state back through the HANDLE
    // `register` now returns (0.2.1 registered from the constructor and read
    // `sessionProjections.stateOf(session, key)`), so the fake registry has to
    // hand one out and the spec has to drive the lifecycle step itself.
    const workingDirectory = new WorkingDirectoryService({
      reflect: { provide: () => {} },
      sessionProjections: {
        register: (definition: DirectoryProjection) => { registered = definition; return { stateOf } },
      },
      systemPrompt: { context: () => {}, getContextOrder: () => 0 },
      on: () => {},
      effect: () => {},
    } as never, {})
    const lifecycle = workingDirectory as unknown as Record<symbol, () => Promise<void>>
    await lifecycle[Service.init]!()
    expect(workingDirectory.get(parent.session as never)).toBe(current)
    const services = happyServices(parent, agent('child'))
    await buildSidechatApi(ctxWith({ ...services, workingDirectory }))['sidechat.start']({ sessionId: 'parent' })
    const options = services.create.mock.calls[0]![0] as {
      sessionId: SessionId; meta: Partial<SessionHeader>; seed: readonly SessionEvent[]; inheritedEventCount: number
    }
    const projection = registered!
    // Control proves that merely changing meta.cwd is insufficient: the
    // dangling-call cut dropped current but retained previous in the seed.
    const unstamped = buildSidechatInheritance(parent.session.snapshotEvents() as never).seed
    expect(unstamped.map(event => event.type)).toEqual(['working-directory/change'])
    expect(unstamped.reduce((cwd, event) => projection.apply(cwd, event as SessionEvent), projection.init({ cwd: current }))).toBe(previous)
    const child = Session.create(options.sessionId, options.seed, {
      ...options.meta, id: options.sessionId, version: SESSION_FORMAT_VERSION, createdAt: Date.now(), isSeeded: true,
    }, SessionLogOffset(options.inheritedEventCount))
    // The attach cwd is the parent HEADER cwd (the workspace path); the STAMP
    // is what carries the live cwd into the child's projection below.
    expect(child.header.cwd).toBe(original)
    expect(options.seed.every((event, index) => event.seq === index)).toBe(true)
    expect(child.ownEvents()[0]?.type).toBe('session/end-seed')
    expect(workingDirectory.get(child)).toBe(current)
    expect(options.seed.at(-2)).toMatchObject({ type: 'working-directory/change', data: { cwd: current } })
  })

  it('creates a seeded subagent-origin child and admits the boundary + question', async () => {
    const parent = agent('parent', {
      events: [
        ev('user/message', 0, { content: [{ type: 'text', text: 'q' }], source: { kind: 'user' } }),
        ev('turn/start', 1, { turn: 1 }),
        ev('step/start', 2, { turn: 1, step: 1 }),
        ev('assistant/message', 3, { turn: 1, step: 1, message: { content: [{ type: 'text', text: 'a' }] } }),
        ev('step/end', 4, { turn: 1, step: 1 }),
        ev('turn/end', 5, { turn: 1, reason: { kind: 'completed' } }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    const result = await api['sidechat.start']({ sessionId: 'parent', question: 'explain the event flow' })

    expect(result.childId).toMatch(/^session-/)
    expect(services.create).toHaveBeenCalledTimes(1)
    const options = services.create.mock.calls[0]![0] as {
      sessionId: string
      meta: Record<string, unknown>
      seed: readonly { type: string; data: Record<string, unknown> }[]
      inheritedEventCount: number
      agentOptions: { provider: string; model: string }
      setup: unknown
    }
    expect(options.sessionId).toBe(result.childId)
    expect(options.meta).toMatchObject({
      parentSession: 'parent',
      origin: 'subagent',
      isSeeded: true,
      delegationDepth: 1,
      agentPreset: 'preset-a',
      cwd: '/p',
    })
    // The fork-marker pair is load-bearing: without it the child's Inbox
    // replays the parent's seed inbox splices and inherits whatever input sat
    // unclaimed in the parent (see sidechat-seed-validation.spec.ts).
    expect(options.inheritedEventCount).toBe(options.seed.length)
    expect(options.agentOptions).toEqual({ provider: 'test', model: 'model-x' })
    // The child carries the parent's completed turns as a verbatim seed,
    // closed by the durable subagent descriptor (honest catalog citizenship:
    // without it the host's subagents.list renders the cold thread as a
    // 'corrupt' diagnostic row).
    expect(options.seed.map(event => event.type)).toEqual([
      'user/message', 'turn/start', 'step/start', 'assistant/message', 'step/end', 'turn/end',
      'subagent/descriptor',
    ])
    expect(options.seed.at(-1)?.data).toMatchObject({
      // The descriptor version is stamped by the host package's
      // snapshotSubagentDescriptor — follow it instead of pinning a literal
      // (bumped 2 → 3 in DSH 0.1.2-alpha.2).
      version: SUBAGENT_DESCRIPTOR_VERSION,
      mode: 'continuable',
      provider: 'sidechat',
      label: sideLabel('explain the event flow'),
      agentProvider: 'test',
      agentModel: 'model-x',
    })
    // First contact is SPLIT: the boundary rides agent.inject (plugin-stamped
    // context, no wake), the question is the follow-up that wakes the driver.
    // The stamp is the plugin's producer-owned kind: session format v4
    // refuses the retired bare `kind: 'plugin'` at log read-back.
    expect(child.inject).toHaveBeenCalledTimes(1)
    const injection = child.inject.mock.calls[0]![0] as { content: Array<{ type: string; text: string }>; source: { kind: string } }
    expect(injection.source).toEqual({ kind: SIDE_INJECTION_SOURCE_KIND })
    expect(injection.source).toEqual({ kind: 'plugin:dsh-better-sidebar' })
    expect(injection.content[0]!.text.startsWith(SIDE_BOUNDARY_PROMPT)).toBe(true)
    expect(injection.content[0]!.text).not.toContain('explain the event flow')
    expect(child.followup).toHaveBeenCalledTimes(1)
    const message = child.followup.mock.calls[0]![0] as { content: Array<{ type: string; text: string }>; source: { kind: string } }
    expect(message.source).toEqual({ kind: 'user' })
    expect(message.content[0]!.text).toBe('explain the event flow')
    // The fork markers alone do not empty the RUNTIME inbox (the projection
    // folds the full log, seed prefix included — see
    // sidechat-seed-validation.spec.ts), so the route must durably clear the
    // child inbox right after create, BEFORE any message is sent: the first
    // side prompt would otherwise claim and send the parent's unclaimed
    // queued input ahead of the boundary + question.
    expect(child.inbox.clear).toHaveBeenCalledTimes(1)
    expect(child.inbox.clear.mock.invocationCallOrder[0])
      .toBeLessThan(child.inject.mock.invocationCallOrder[0]!)
    expect(child.inbox.clear.mock.invocationCallOrder[0])
      .toBeLessThan(child.followup.mock.invocationCallOrder[0]!)
    expect(services.rename).toHaveBeenCalledWith(child.session, sideLabel('explain the event flow'))
  })

  it('synthetically closes an in-progress parent turn inside the seed', async () => {
    const parent = agent('parent', {
      events: [
        ev('user/message', 0, { content: [{ type: 'text', text: 'q' }], source: { kind: 'user' } }),
        ev('turn/start', 1, { turn: 1 }),
        ev('step/start', 2, { turn: 1, step: 1 }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'what now?' })

    const options = services.create.mock.calls[0]![0] as { seed: Array<{ type: string; data: Record<string, unknown> }> }
    expect(options.seed.map(event => event.type)).toEqual([
      'user/message', 'turn/start', 'step/start', 'step/end', 'turn/end',
      'subagent/descriptor',
    ])
    expect(options.seed.at(-2)?.data).toEqual({ turn: 1, reason: { kind: 'interrupted' } })
  })

  it('falls back to the snapshot when a tool call is still executing', async () => {
    const parent = agent('parent', {
      events: [
        ev('user/message', 0, { content: [{ type: 'text', text: 'q' }], source: { kind: 'user' } }),
        ev('turn/start', 1, { turn: 1 }),
        ev('step/start', 2, { turn: 1, step: 1 }),
        ev('tool/call', 3, { turn: 1, step: 1, callId: 'c1', name: 'bash', arguments: '{"cmd":"sleep"}' }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'what now?' })

    const options = services.create.mock.calls[0]![0] as { seed: Array<{ type: string }> }
    // Cut BEFORE the open turn: only the pending user message is inherited.
    expect(options.seed.map(event => event.type)).toEqual(['user/message', 'subagent/descriptor'])
    // The snapshot rides the injection, not the follow-up question.
    const injection = child.inject.mock.calls[0]![0] as { content: Array<{ text: string }> }
    expect(injection.content[0]!.text).toContain('`bash` (executing)')
    const message = child.followup.mock.calls[0]![0] as { content: Array<{ text: string }> }
    expect(message.content[0]!.text).toBe('what now?')
  })

  it('queues the parent snapshot for the first native message without starting a turn', async () => {
    const parent = agent('parent', {
      events: [
        ev('user/message', 0, { content: [{ type: 'text', text: 'q' }], source: { kind: 'user' } }),
        ev('turn/start', 1, { turn: 1 }),
        ev('step/start', 2, { turn: 1, step: 1 }),
        ev('tool/call', 3, { turn: 1, step: 1, callId: 'c1', name: 'bash', arguments: '{"cmd":"sleep"}' }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent' })

    // The empty thread carries the same fork-marker pair (isSeeded +
    // inheritedEventCount = seed length) as the prompted create.
    const options = services.create.mock.calls[0]![0] as {
      meta: Record<string, unknown>
      seed: readonly { type: string }[]
      inheritedEventCount: number
    }
    expect(options.meta.isSeeded).toBe(true)
    expect(options.inheritedEventCount).toBe(options.seed.length)

    expect(child.followup).not.toHaveBeenCalled()
    expect(child.inbox.clear).toHaveBeenCalledTimes(1)
    expect(services.rename).toHaveBeenCalledWith(child.session, SIDE_NEW_THREAD_TITLE)
    expect(child.inject).toHaveBeenCalledTimes(1)
    const injection = child.inject.mock.calls[0]![0] as { content: Array<{ text: string }>; source: { kind: string } }
    expect(injection.source.kind).toBe(SIDE_INJECTION_SOURCE_KIND)
    expect(injection.content[0]!.text.startsWith(SIDE_BOUNDARY_PROMPT)).toBe(true)
    expect(injection.content[0]!.text).toContain('`bash` (executing)')
  })

  it('inherits the parent CURRENT model selection, not the stale options snapshot', async () => {
    const parent = agent('parent', {
      provider: 'ark-code',
      model: 'glm-5.3-flash', // the creation-time deployment default (agent.options)
      events: [
        ev('request/header', 0, { header: { config: { provider: 'ark-code', model: 'glm-5.3-flash' } } }),
        // A composer switch NEVER rewrites agent.options — it appends this
        // durable event and the session-local selection routes requests.
        // The child must inherit the model the parent's composer shows, not
        // the frozen creation default (issue #368: side threads silently
        // ran the deployment default after an explicit parent switch).
        ev('model/selection', 1, { provider: 'openrouter', model: 'ox-alpha', reasoningEffort: 'high' }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'side question' })

    const options = services.create.mock.calls[0]![0] as {
      agentOptions: Record<string, unknown>
      seed: readonly { type: string; data: Record<string, unknown> }[]
    }
    expect(options.agentOptions).toEqual({ provider: 'openrouter', model: 'ox-alpha', reasoningEffort: 'high' })
    // The durable descriptor keeps the same route (honest catalog row).
    expect(options.seed.at(-1)?.data).toMatchObject({
      agentProvider: 'openrouter',
      agentModel: 'ox-alpha',
    })
  })

  it('inherits the parent last-used route from its request headers when no explicit switch is pending', async () => {
    const parent = agent('parent', {
      // agent.options still holds the creation default...
      provider: 'ark-code',
      model: 'glm-5.3-flash',
      events: [
        // ...but the session has been running on another route since.
        ev('request/header', 0, { header: { config: { provider: 'gemini', model: 'gemini-3.7-flash-high' } } }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'side question' })

    const options = services.create.mock.calls[0]![0] as { agentOptions: Record<string, unknown> }
    expect(options.agentOptions).toEqual({ provider: 'gemini', model: 'gemini-3.7-flash-high' })
  })

  it('inherits reasoningEffort from request headers when not marked as adapter default', async () => {
    const parent = agent('parent', {
      provider: 'ark-code',
      model: 'glm-5.3-flash',
      events: [
        ev('request/header', 0, {
          header: {
            config: { provider: 'openrouter', model: 'ox-alpha', reasoningEffort: 'high' },
          },
        }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'side question' })

    const options = services.create.mock.calls[0]![0] as { agentOptions: Record<string, unknown> }
    expect(options.agentOptions).toEqual({
      provider: 'openrouter',
      model: 'ox-alpha',
      reasoningEffort: 'high',
    })
  })

  it('drops adapter-default reasoningEffort from request headers', async () => {
    const parent = agent('parent', {
      provider: 'ark-code',
      model: 'glm-5.3-flash',
      events: [
        ev('request/header', 0, {
          header: {
            config: { provider: 'openrouter', model: 'ox-alpha', reasoningEffort: 'low' },
            adapterDefaults: { reasoningEffort: true },
          },
        }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'side question' })

    const options = services.create.mock.calls[0]![0] as { agentOptions: Record<string, unknown> }
    expect(options.agentOptions).toEqual({
      provider: 'openrouter',
      model: 'ox-alpha',
    })
  })

  it('clears stale parent options reasoningEffort when parent switches to a model without effort', async () => {
    const parent = agent('parent', {
      provider: 'oai',
      model: 'o1',
      reasoningEffort: 'high',
      events: [
        ev('model/selection', 0, { provider: 'ark-code', model: 'glm-5.3-flash' }),
      ],
    })
    const child = agent('child')
    const services = happyServices(parent, child)
    const api = buildSidechatApi(ctxWith(services))

    await api['sidechat.start']({ sessionId: 'parent', question: 'side question' })

    const options = services.create.mock.calls[0]![0] as { agentOptions: Record<string, unknown> }
    expect(options.agentOptions).toEqual({
      provider: 'ark-code',
      model: 'glm-5.3-flash',
    })
    expect(options.agentOptions.reasoningEffort).toBeUndefined()
  })

  it('rejects a non-running parent', async () => {
    const parent = agent('parent', { events: [] })
    const child = agent('child')
    const services = happyServices(parent, child)
    const idle = ctxWith({
      ...services,
      agents: { ...services.agents, get: vi.fn((_id: unknown) => undefined) },
    })
    const idleApi = buildSidechatApi(idle)
    await expect(idleApi['sidechat.start']({ sessionId: 'parent', question: 'q' })).rejects.toThrow(/not running/)
  })

  it('degrades when the agents service is absent', async () => {
    const api = buildSidechatApi(ctxWith({}))
    await expect(api['sidechat.start']({ sessionId: 'parent', question: 'q' })).rejects.toThrow(SidebarError)
  })
})

describe('sidechat.dispose', () => {
  it('disposes the created thread agent', async () => {
    const parent = agent('parent', { events: [] })
    const dispose = vi.fn(async () => {})
    const create = vi.fn(async (_options: unknown): Promise<Handle> => ({
      agent: agent('child'),
      dispose,
    }))
    const services = happyServices(parent, agent('child'))
    services.agents.create = create
    const api = buildSidechatApi(ctxWith(services))
    const { childId } = await api['sidechat.start']({ sessionId: 'parent', question: 'q' })
    await api['sidechat.dispose']({ childId })
    expect(dispose).toHaveBeenCalledTimes(1)
    // A second dispose is a harmless no-op.
    await api['sidechat.dispose']({ childId })
    expect(dispose).toHaveBeenCalledTimes(1)
  })
})
