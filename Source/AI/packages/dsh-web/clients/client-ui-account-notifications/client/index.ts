import type { Context } from '@deepseek-ai/cordis'
import type {} from '@deepseek-ai/dsh-client-locale/client'
import type {} from '@deepseek-ai/dsh-client-ui-settings/client'
import type {} from '@deepseek-ai/dsh-client-ui-renderer/client'
import type {} from '@deepseek-ai/dsh-client-ui-settings-account/client'
import { AccountNotifications, HostedAccountNotifications } from './AccountNotifications.tsx'
import { en, zh } from './locales.ts'

export const inject = ['slots', 'locale', 'accountUi', 'settingsShell']

export function apply(ctx: Context): void {
  ctx.effect(() => ctx.locale.register('account.notifications', { en, zh }), 'DeepSeek notifications translations')
  let dismissed: string | undefined
  const operations = () => ({ hooks: { account: ctx.accountUi.state },
    isDismissed: (id: string) => dismissed === id,
    dismiss: (id: string) => { dismissed = id },
  })
  if (location.hash === '#heron-ai-view=hosted' || location.hash === '#heron-ai-view=dock') {
    ctx.slots.inject('shell.overlay', () => ctx.slots.register({
      name: 'shell.overlay', id: 'deepseek-account-notifications', locale: 'account.notifications',
      inject: () => ({ ...operations(), openAccount: () => ctx.settingsShell.open('account') }),
    }, HostedAccountNotifications))
  } else {
    ctx.slots.inject('settings.launcher.notifications', () => ctx.slots.register({
      name: 'settings.launcher.notifications', locale: 'account.notifications', inject: operations,
    }, AccountNotifications))
  }
}
