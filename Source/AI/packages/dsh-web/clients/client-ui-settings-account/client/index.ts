import type { Context } from '@deepseek-ai/cordis'
import type {} from '@deepseek-ai/dsh-api-remotes/client'
import type {} from '@deepseek-ai/dsh-api-remote-access/client'
import type {} from '@deepseek-ai/dsh-client-locale/client'
import type {} from '@deepseek-ai/dsh-client-ui-settings/client'
import type {} from '@deepseek-ai/dsh-client-ui-renderer/client'
import type { AccountState } from '@deepseek-ai/dsh-deepseek-account/types'
import type { AccountUiState } from './account-ui.ts'
import { AccountMenu } from './AccountMenu.tsx'
import { AccountSection, type AccountSectionInjected } from './AccountSection.tsx'
import { en, zh, type AccountKey } from './locales.ts'
export type { AccountUi, AccountUiState, AccountNotificationsOwnerProps } from './account-ui.ts'

declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface LocaleNamespaceMap { 'settings.account': AccountKey }
}

export const inject = ['slots', 'locale', 'remote', 'remote.account', 'remoteAccess', 'managedHost']

export function apply(ctx: Context): void {
  const host = ctx.get('managedHost') as { info: { deepSeekAccount?: boolean } }
  if (!host.info.deepSeekAccount) return
  ctx.effect(() => ctx.locale.register('settings.account', { en, zh }), 'DeepSeek account translations')
  const t = ctx.locale.bind('settings.account')
  ctx.remoteAccess.whenAccess('account/watch', function* () {
    let snapshot: AccountUiState = { failed: false }
    let ended = false
    const listeners = new Set<() => void>()
    const publish = (next: AccountUiState) => {
      if (ended) return
      snapshot = next
      for (const listener of listeners) listener()
    }
    const state = {
      getSnapshot: () => snapshot,
      subscribe: (listener: () => void) => { listeners.add(listener); return () => { listeners.delete(listener) } },
    }
    const stream = ctx.remote.$stream<AccountState>({
      name: 'DeepSeek account', open: signal => ctx.remote.account.watch(signal),
      ended: () => new Error('DeepSeek account stream ended'), carrierFailed: () => publish({ failed: true }),
    })
    yield () => { ended = true; void stream.dispose() }
    ctx.provide('accountUi', { state })
    const operations: AccountSectionInjected = {
      hooks: { account: state },
      async updateKey(key) {
        const result = key == null ? await ctx.remote.account.clearKey() : await ctx.remote.account.setKey(key)
        if (!result.ok) return result.error.code
        stream.restart()
      },
      refreshAccount() { void ctx.remote.account.getState().catch(() => undefined).finally(() => stream.restart()) },
    }
    void (async () => {
      for await (const frame of stream) {
        if (ended) return
        publish({ state: frame.value, failed: false })
        frame.accept()
      }
    })().catch(() => publish({ failed: true }))
    ctx.slots.inject('settings.launcher', () => ctx.slots.register({
      name: 'settings.launcher', locale: 'settings.account', inject: () => operations,
      children: { 'settings.launcher.notifications': { kind: 'single', scope: 'root' } },
    }, AccountMenu))
    ctx.slots.inject('settings.section', () => ctx.slots.register({
      name: 'settings.section', id: 'account', order: 5, label: () => t('nav'),
      locale: 'settings.account', inject: () => operations,
    }, AccountSection))
  })
}
