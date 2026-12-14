// Reuse the wire message contracts. The typed errors come from util/error and llm/llm.
export { BlockAssembler } from '../../../packages/dsh-web/wire/llm/assembler.ts'
export { createAssistantMessage, createSystemMessage, createToolResultMessage } from '../../../packages/dsh-web/wire/llm/message.ts'

export class HarnessError extends Error {
  code
  constructor(message, code, options) {
    super(message, options)
    this.code = code
    this.name = new.target.name
  }
}

export class LlmError extends HarnessError {
  failure
  constructor(message, code, options) {
    if (typeof message !== 'string' || message.length === 0) throw new Error('LlmError message must be a non-empty string')
    if (typeof code !== 'string' || code.length === 0) throw new Error('LlmError code must be a non-empty string')
    if (options?.status !== undefined && (!Number.isInteger(options.status) || options.status < 100 || options.status > 599)) {
      throw new Error('LlmError status must be an integer from 100 through 599')
    }
    if (options?.providerRetryAfterMs !== undefined && (!Number.isFinite(options.providerRetryAfterMs) || options.providerRetryAfterMs <= 0)) {
      throw new Error('LlmError providerRetryAfterMs must be a positive finite number')
    }
    if (options?.requestId !== undefined && (typeof options.requestId !== 'string' || options.requestId.length === 0)) {
      throw new Error('LlmError requestId must be a non-empty string')
    }
    super(message, code, options)
    this.name = 'LlmError'
    this.failure = Object.freeze({
      message,
      code,
      ...options?.status === undefined ? {} : {
        status: options.status
      },
      ...options?.providerRetryAfterMs === undefined ? {} : {
        providerRetryAfterMs: options.providerRetryAfterMs
      },
      ...options?.requestId === undefined ? {} : {
        requestId: options.requestId
      },
      ...options?.offloadImages === undefined ? {} : {
        offloadImages: options.offloadImages
      }
    })
  }
  static fromFailure(failure, options) {
    return new LlmError(failure.message, failure.code, {
      ...failure,
      ...options
    })
  }
}
