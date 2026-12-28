export interface AccountState {
  readonly configured: boolean
  readonly code: string | null
  readonly notice: string | null
  readonly balance: {
    readonly isAvailable: boolean
    readonly balanceInfos: readonly {
      readonly currency: 'CNY' | 'USD'
      readonly totalBalance: string
      readonly grantedBalance: string
      readonly toppedUpBalance: string
    }[]
  } | null
}
