/** Create a seeded side thread and release the agent created for it. */
import { randomUUID } from 'node:crypto'
import { createUserMessage, ReasoningEffortId } from '@deepseek-ai/dsh-llm'
import {
  installModelSelection,
  type Agent,
  type AgentSetup,
  type CreateAgentOptions,
} from '@deepseek-ai/dsh-agent'
import { snapshotSubagentDescriptor } from '@deepseek-ai/dsh-subagent'
import type { Context as CordisContext } from '@deepseek-ai/cordis'
import type { SessionEvent, SessionId, SessionLogOffset } from '@deepseek-ai/dsh-session'
import type {
  Context,
  SidebarAgentPresetsService,
  SidebarSessionTitleService,
} from './context-types.ts'
import {
  buildSidechatInheritance,
  parentModelSelection,
  resolvePresetId,
  SIDE_BOUNDARY_PROMPT,
  SIDE_INJECTION_SOURCE_KIND,
  SIDE_NEW_THREAD_TITLE,
  sideLabel,
  type SeedEvent,
  type SidechatLogEvent,
} from './sidechat-core.ts'
import type { AssistantLiveBuffer } from './assistant-live.ts'
import { resolveSidebarConfig, type ResolvedSidebarConfig } from './config.ts'
import { requireString, SidebarError } from './wire.ts'

/**
 * The plugin's producer-owned message source kind. Message sources are a
 * merge-extensible sum type — DSH 0.1.7 has no shared catch-all `plugin`
 * kind, so every producer declares its own in its own module (the same
 * `declare module` seam dsh-time-context / dsh-tmux-context use). The kind
 * itself is {@link SIDE_INJECTION_SOURCE_KIND}: exactly the `plugin:<name>`
 * value DSH's own v3→v4 migration derives for the rows this plugin wrote
 * under 0.1.6, so old and new logs carry one shape.
 */
declare module '@deepseek-ai/dsh-llm' {
  interface MessageSourceMap {
    /** Side-chat context injection (boundary prompt + parent snapshot). */
    'dsh-better-sidebar': { kind: typeof SIDE_INJECTION_SOURCE_KIND }
  }
}

export interface SidechatRoutes {
  /** Create a child session seeded from the parent. */
  'sidechat.start'(payload: unknown): Promise<{ childId: string }>
  /** Release the created agent while keeping the session and history. */
  'sidechat.dispose'(payload: unknown): Promise<{ accepted: true }>
}

/** Build the setup every side thread shares: mount the preset (when one
 *  resolved) and install the host's model-selection pre-step listener.
 *
 *  0.2.2 moved ROUTING onto the agent's own `AgentModel`, but the
 *  `[model changed: …]` notice is still appended by the listener
 *  `installModelSelection` registers, and the host installs it in every one of
 *  its own setups (`api-session-controller`'s composeAgent, `dsh-acp`,
 *  `dsh-headless`). The 0.2.2 adaptation dropped it here (#1134), so the next
 *  model kept answering as if the turns above had used its own route. Install
 *  once per agent, before `presets.mount` — the host's order. */
function threadSetup(mount?: (agentCtx: CordisContext) => Promise<void>): AgentSetup {
  return async (agentCtx: CordisContext) => {
    installModelSelection(agentCtx)
    if (mount !== undefined) await mount(agentCtx)
  }
}

/** Resolve the parent's preset and build the child's composition setup
 *  (mirror of api-proxy's composeAgent: preset mount + model-selection install,
 *  while the child carries the parent's provider/model in agentOptions). */
async function composeChildSetup(
  ctx: Context,
  presetId: string | undefined,
): Promise<{ agentPreset?: string; setup: AgentSetup }> {
  const presets = ctx.get('agentPresets') as SidebarAgentPresetsService | undefined
  if (presets === undefined) {
    return { setup: threadSetup() }
  }
  const resolved = await presets.resolve(presetId)
  return {
    agentPreset: resolved.id,
    setup: threadSetup(async (agentCtx) => { await presets.mount(agentCtx, resolved.id) }),
  }
}

/** The live thread agent, or undefined (cold — the caller resumes). */
function liveThreadAgent(ctx: Context, childId: string): Agent | undefined {
  const agents = ctx.get('agents') as { get(id: string): Agent | undefined } | undefined
  return agents?.get(childId)
}

/**
 * The host's session-controller face, read STRUCTURALLY (the plugin never
 * imports host types): `resolveAgent` resumes a stored session into a live
 * agent, or reports a Session-domain failure instead of throwing.
 */
interface SessionControllerFace {
  resolveAgent?: (sessionId: string) => Promise<{ agent?: unknown; error?: unknown } | undefined>
}

/**
 * The parent agent a side thread inherits from.
 *
 * A stored conversation opened from the sidebar has history but no live agent —
 * no turn has run since the process started — and "absent from the LIVE
 * registry" is not "not running": the host can resume it, and that is exactly
 * what the session controller exposes. So the live registry stays the fast path
 * (and is never second-guessed when it answers), and only a miss asks the
 * controller. Anything short of `{ agent }` — a composition with no controller,
 * a resume that throws, or a Session-domain `{ error }` — is reported as "not
 * running", the failure this path has always produced.
 * @param ctx - host plugin context.
 * @param sessionId - the parent session the thread forks from.
 * @returns the parent agent, or undefined when it cannot be obtained.
 */
async function parentAgentOf(ctx: Context, sessionId: string): Promise<Agent | undefined> {
  const live = liveThreadAgent(ctx, sessionId)
  if (live !== undefined) return live
  const controller = ctx.get('sessionController') as SessionControllerFace | undefined
  if (typeof controller?.resolveAgent !== 'function') return undefined
  try {
    const resolved = await controller.resolveAgent(sessionId)
    const agent = resolved?.agent
    return agent === undefined || agent === null ? undefined : agent as Agent
  } catch {
    // A resume failure is not an agent: keep the honest "not running".
    return undefined
  }
}

export function buildSidechatApi(
  ctx: Context,
  live?: AssistantLiveBuffer,
  resolved: ResolvedSidebarConfig = resolveSidebarConfig(undefined),
): SidechatRoutes {
  const threadDisposers = new Map<string, () => Promise<void>>()
  const offAutoTitle = ctx.on('session/event', (session, event) => {
    if (event.type !== 'user/message') return
    const liveSession = session as {
      header?: { origin?: string }
      snapshotEvents?: () => readonly { type?: string; data?: { title?: unknown } }[]
    } | undefined
    if (liveSession?.header?.origin !== 'subagent') return
    const data = event.data as { source?: { kind?: unknown }; content?: readonly { type?: unknown; text?: unknown }[] } | undefined
    if (data?.source?.kind !== 'user' || !Array.isArray(data.content)) return
    const currentTitle = liveSession.snapshotEvents?.().findLast(row => row.type === 'session/title')?.data?.title
    if (currentTitle !== SIDE_NEW_THREAD_TITLE) return
    const text = data.content
      .filter((block): block is { type: 'text'; text: string } => block?.type === 'text' && typeof block.text === 'string')
      .map(block => block.text)
      .join(' ')
      .trim()
    if (text === '') return
    const titles = ctx.get('sessionTitle') as SidebarSessionTitleService | undefined
    try { titles?.rename(session, sideLabel(text)) } catch {
      // Non-fatal: the thread stays usable under its default title.
    }
  })
  ctx.effect(() => offAutoTitle, 'better-sidebar: temp-chat auto-title')
  return {
    'sidechat.start': async (payload: unknown) => {
      const sessionId = requireString(payload, 'sessionId')
      const rawQuestion = (payload as { question?: unknown }).question
      const question = typeof rawQuestion === 'string' ? rawQuestion.trim() : ''
      // The parent may be a COLD stored conversation (opened from the sidebar
      // after a restart): ask the host to resume it before refusing.
      const parent = await parentAgentOf(ctx, sessionId)
      if (parent === undefined) {
        throw new SidebarError('sidechat-error', `parent session "${sessionId}" is not running`, 409)
      }
      const parentSession = parent.session
      const workingDirectory = ctx.get('workingDirectory')
      // Two different questions, two different answers. The Host's workspace
      // attach requires the child's HEADER cwd to EQUAL the workspace path
      // (packages/workspace/workspace/src/entity.ts), so `meta.cwd` comes from
      // the parent HEADER. The live cwd — where the reader `cd`-ed to — is
      // still what the child's tools must run in, and it reaches the child
      // through the seeded `working-directory/change` stamp below.
      const headerCwd = parentSession.header.cwd
      const liveCwd = workingDirectory?.get(parentSession)
      const attachCwd = headerCwd ?? liveCwd
      const stampCwd = liveCwd ?? headerCwd
      // The parent's CURRENT model route. agent.options freezes the
      // creation-time deployment default — a composer model switch rides
      // `model/selection` events + the session-local selection and never
      // rewrites options — so the child inherits the durable projection
      // (falling back to the options snapshot only when the log carries no
      // selection at all). Inheriting parent.options verbatim silently
      // shipped the stale default instead of the model the user sees
      // selected in the parent composer (#368).
      const parentSelection = parentModelSelection(
        parentSession.snapshotEvents() as unknown as readonly SidechatLogEvent[],
      )
      const routeProvider = parentSelection?.provider ?? parent.options.provider
      const routeModel = parentSelection?.model ?? parent.options.model
      const inheritance = buildSidechatInheritance(
        parentSession.snapshotEvents() as unknown as readonly SidechatLogEvent[],
        live?.chunksFor(sessionId) ?? [],
      )
      const { agentPreset, setup } = await composeChildSetup(
        ctx,
        resolvePresetId(parentSession.header, parentSession.snapshotEvents()),
      )
      const childId = `session-${randomUUID()}` as SessionId
      const label = question === '' ? SIDE_NEW_THREAD_TITLE : sideLabel(question)
      // Honest catalog citizenship: the durable descriptor keeps the thread
      // a HEALTHY row in the host's subagents.list — a cold child without
      // one is deterministically rendered as a 'corrupt' diagnostic. The
      // SubagentView filters the 'Side: ' label out, so the topology UI
      // stays noise-free; the row only serves enumeration correctness.
      const descriptor = snapshotSubagentDescriptor({
        mode: 'continuable',
        provider: 'sidechat',
        label,
        ...(routeProvider === undefined ? {} : { agentProvider: routeProvider }),
        ...(routeModel === undefined ? {} : { agentModel: routeModel }),
      })
      // A truncated inheritance can end before the parent's last directory
      // change. Header cwd alone cannot win: the host projection replays seed
      // working-directory/change events over it. Stamp the committed directory
      // (the parent's LIVE cwd) at the seed boundary, using the host-owned event
      // rather than refolding its history or asking set() to enqueue a
      // synthetic user notice.
      const directorySeed: SeedEvent[] = workingDirectory === undefined ? [] : [{
        type: 'working-directory/change',
        seq: inheritance.seed.length,
        time: Date.now(),
        data: { cwd: stampCwd },
      }]
      const descriptorEvent: SeedEvent = {
        type: 'subagent/descriptor',
        seq: inheritance.seed.length + directorySeed.length,
        time: Date.now(),
        data: descriptor as unknown as Record<string, unknown>,
      }
      const seed = [...inheritance.seed, ...directorySeed, descriptorEvent]
      // Fork-marker fields (the exact shape the host's own session.fork uses,
      // api-session-controller): without `isSeeded` + `inheritedEventCount` the
      // session treats the whole seed as the child's OWN events, so the child's
      // Inbox constructor replays the parent's `agent/inbox/spliced` events and
      // inherits whatever input sat UNCLAIMED in the parent at the click moment
      // (a queued follow-up, or a tool-result context spliced into next-step
      // between step boundaries of a long-running turn). The first side prompt
      // would then claim and send that stale message BEFORE the boundary +
      // question. The marker keeps `ownEvents()` at the end-seed boundary, so
      // the inherited inbox replays to empty.
      const targetEffort = parentSelection !== undefined
        ? (parentSelection.reasoningEffort === undefined ? undefined : ReasoningEffortId(parentSelection.reasoningEffort))
        : parent.options.reasoningEffort
      const childAgentOptions: CreateAgentOptions['agentOptions'] = {
        ...parent.options,
        ...(routeProvider === undefined ? {} : { provider: routeProvider }),
        ...(routeModel === undefined ? {} : { model: routeModel }),
      }
      if (targetEffort !== undefined) {
        childAgentOptions.reasoningEffort = targetEffort
      } else {
        delete childAgentOptions.reasoningEffort
      }
      const options: CreateAgentOptions = {
        sessionId: childId,
        meta: {
          ...(attachCwd === undefined ? {} : { cwd: attachCwd }),
          parentSession: parentSession.id,
          isSeeded: true,
          origin: 'subagent',
          delegationDepth: (parentSession.header.delegationDepth ?? 0) + 1,
          ...(agentPreset === undefined ? {} : { agentPreset }),
        },
        seed: seed as unknown as readonly SessionEvent[],
        // Branded number, compile-time only: DSH Desktop's plugin-facing
        // `@deepseek-ai/dsh-session` surface carries the type but not the runtime
        // stamp, so importing the value aborts the whole host half at load time.
        // `Array#length` is a non-negative safe integer by construction — exactly
        // what the upstream stamp asserts — so the cast is lossless here.
        inheritedEventCount: seed.length as SessionLogOffset,
        agentOptions: childAgentOptions,
        setup,
        // Budget of the create call, from the deployment's own settings: the
        // seed copies the parent's whole log, so a large parent needs more than
        // any constant can guess. The registry detaches the handle before it
        // becomes visible, so the child is never cancelled by this.
        signal: AbortSignal.timeout(resolved.createTimeoutMs),
      }
      const agents = ctx.get('agents') as { create(options: CreateAgentOptions): Promise<{ agent: Agent; dispose(): Promise<void> }> } | undefined
      if (agents?.create === undefined) {
        throw new SidebarError('sidechat-error', 'the agents service is unavailable', 503)
      }
      let handle: { agent: Agent; dispose(): Promise<void> }
      try {
        handle = await agents.create(options)
      } catch (error) {
        throw new SidebarError('sidechat-error', `thread creation failed: ${error instanceof Error ? error.message : String(error)}`, 500)
      }
      try {
        // The live inbox folds the full log, including inherited splices.
        // Clear inherited input before queuing the child's own context.
        handle.agent.inbox.clear()
        const context = [SIDE_BOUNDARY_PROMPT]
        if (inheritance.snapshot !== null) context.push(inheritance.snapshot)
        // Injection queues next-step context without starting a turn. The
        // native composer supplies the first user message through the host.
        handle.agent.inject(createUserMessage({
          content: [{ type: 'text', text: context.join('\n\n') }],
          source: { kind: SIDE_INJECTION_SOURCE_KIND },
        }))
        if (question !== '') {
          handle.agent.followup(createUserMessage({
            content: [{ type: 'text', text: question }],
            source: { kind: 'user' },
          }))
        }
      } catch (error) {
        await handle.dispose().catch(() => {})
        throw error
      }
      threadDisposers.set(childId, () => handle.dispose())
      const titles = ctx.get('sessionTitle') as SidebarSessionTitleService | undefined
      try { titles?.rename(handle.agent.session, label) } catch {
        // The agent remains usable if the title service rejects the rename.
      }
      return { childId }
    },

    'sidechat.dispose': async (payload: unknown) => {
      const childId = requireString(payload, 'childId')
      const dispose = threadDisposers.get(childId)
      if (dispose !== undefined) {
        threadDisposers.delete(childId)
        try {
          await dispose()
        } catch {
          // The agent may already be gone (restart); the session persists.
        }
      }
      return { accepted: true as const }
    },

  }
}
