import type { HostObservable } from '@deepseek-ai/dsh-client-ui-slots'
import type { AccountState } from '@deepseek-ai/dsh-deepseek-account/types'

export interface AccountUiState {
  readonly state?: AccountState
  readonly failed: boolean
}
export interface AccountUi { state: HostObservable<AccountUiState> }
export interface AccountNotificationsOwnerProps { openAccount: () => void }

declare module '@deepseek-ai/cordis' {
  interface Context { accountUi: AccountUi }
}
declare module '@deepseek-ai/dsh-client-ui-slots' {
  interface SlotMap {
    'settings.launcher.notifications': { kind: 'single'; scope: 'root'; owner: AccountNotificationsOwnerProps }
  }
}
