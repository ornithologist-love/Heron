/** Profile-owned registrations; refreshing catalog metadata leaves remote executions running. */
import type { Context } from '@deepseek-ai/cordis'
import type { AgentModelCatalog } from '@deepseek-ai/dsh-llm'
import type { AgentProtocolDriver, AgentSessionOption } from '@deepseek-ai/dsh-agent'

export interface AgentSessionOptionsService {
  register(provider: string, describe: (model: string, session: string) => Promise<readonly AgentSessionOption[]>,
    write: (session: string, model: string, option: string, value: string | boolean) => Promise<void>): () => void
  snapshot(session: string, provider: string, model: string): Promise<Record<string, string | boolean>>
  remember(session: string, provider: string, option: string, value: string | boolean): Promise<void>
}

declare module '@deepseek-ai/cordis' {
  interface Context {
    agentSessionOptions: AgentSessionOptionsService
  }
}

interface Profile extends AgentModelCatalog, AgentProtocolDriver {
  sessionOptions(model: string, session?: string): Promise<readonly AgentSessionOption[]>
  writeSessionOption(session: string, model: string, option: string, value: string | boolean): Promise<void>
}

export interface ProfileRegistration {
  (): void
  refresh(): void
}

export function registerAgentProfile(ctx: Context, provider: string, profile: Profile): ProfileRegistration {
  const releaseCatalog = ctx.llm.registerAgentCatalog([provider], profile)
  let releaseProtocol: (() => void) | undefined
  let releaseOptions: (() => void) | undefined
  try {
    releaseProtocol = ctx.agents.registerProtocol(provider, profile)
    releaseOptions = ctx.agentSessionOptions.register(provider,
      (model, session) => profile.sessionOptions(model, session),
      (session, model, option, value) => profile.writeSessionOption(session, model, option, value))
  } catch (error) {
    releaseProtocol?.(); releaseCatalog()
    throw error
  }
  let disposed = false
  const dispose = () => {
    if (disposed) return
    disposed = true
    releaseOptions?.(); releaseProtocol?.(); releaseCatalog()
  }
  dispose.refresh = () => {
    if (disposed) throw new Error('ACP profile has been disposed')
    releaseCatalog.refresh()
    ctx.emit('llm/models-updated', provider)
  }
  return dispose
}
