/** Account usage belongs to its ACP Provider; the shared quota service only presents it. */
import type { Context } from '@deepseek-ai/cordis'
import { createAcpQuotaProviders, type AcpQuotaProvider } from '../../../quota-providers.mjs'

declare module '@deepseek-ai/cordis' {
  interface Context {
    quota: { registerProvider(provider: AcpQuotaProvider): () => void }
  }
}

export function installAcpQuota(ctx: Context): void {
  ctx.inject(['quota'], scope => {
    for (const provider of createAcpQuotaProviders()) scope.effect(() => scope.quota.registerProvider(provider))
  })
}
