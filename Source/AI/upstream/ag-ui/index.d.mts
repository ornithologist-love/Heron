import type { Context } from '@deepseek-ai/cordis'
import type { AgentSessionOption } from '@deepseek-ai/dsh-agent'
import type { LlmModelInfo, Message, StreamChunk } from '@deepseek-ai/dsh-llm'
import type { AgentActivity } from '@deepseek-ai/dsh-session'

export interface AguiContinuation {
  binding?: string
  threadId?: string
  conversationId?: string
  pending?: boolean
}
export interface AguiCredentials {
  resolve(ref: string): Promise<string | { value: string } | undefined>
}
export interface AguiInput {
  model: string
  messages: readonly Message[]
  reasoningEffort?: string
  cwd?: string
  signal?: AbortSignal
  options?: Readonly<Record<string, string | boolean>>
  continuation?: AguiContinuation
  checkpoint?(state: AguiContinuation): void | Promise<void>
  reportActivity?(activity: AgentActivity): void
  /** Opaque caller data remains available to Provider request adapters. */
  [key: string]: unknown
}
export interface AguiContext extends AguiInput {
  runId: string
  signal: AbortSignal
  continuation: AguiContinuation & { threadId: string }
  options: Readonly<Record<string, string | boolean>>
}
export interface AguiProvider {
  id: string
  name?: string
  endpoint: string | ((input: AguiInput) => string | Promise<string>)
  credential?: string
  headers?: Record<string, string> | ((context: AguiContext, credentials: AguiCredentials) => Record<string, string> | Promise<Record<string, string>>)
  auth?(headers: Headers, context: AguiContext, credentials: AguiCredentials): void | Promise<void>
  models?: readonly Omit<LlmModelInfo, 'provider'>[]
  listModels?(): readonly Omit<LlmModelInfo, 'provider'>[] | Promise<readonly Omit<LlmModelInfo, 'provider'>[]>
  sessionOptions?(model: string): readonly AgentSessionOption[] | Promise<readonly AgentSessionOption[]>
  buildRequest?(context: AguiContext): unknown | Promise<unknown>
  parseEvent?(event: Record<string, unknown>, context: AguiContext): unknown | Promise<unknown>
  refresh?(): void
  drainAfterDone?: boolean
}
export interface AguiService {
  register(provider: AguiProvider): () => void
  models(id: string): Promise<readonly LlmModelInfo[]>
  options(id: string, model: string): Promise<readonly AgentSessionOption[]>
  refresh(id: string): void
  stream(id: string, input: AguiInput): AsyncIterable<StreamChunk>
}
declare module '@deepseek-ai/cordis' { interface Context { agui: AguiService } }
export interface AguiConfiguredProvider { name?: string; endpoint: string; credential?: string; models?: readonly { id: string; name?: string }[] }
export function apply(ctx: Context, config?: { providers?: Record<string, AguiConfiguredProvider> }): void
export function runAgui(provider: AguiProvider, input: AguiInput, dependencies?: { credentials?: AguiCredentials; fetch?: typeof fetch }): AsyncGenerator<StreamChunk>
export class AguiError extends Error { code: string; details: Record<string, unknown>; constructor(code: string, message: string, details?: Record<string, unknown>) }
