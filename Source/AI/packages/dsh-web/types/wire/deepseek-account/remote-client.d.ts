import type { RemoteResult, RemoteStreamHandle, TypertRemoteInfo } from '@deepseek-ai/dsh-typert-protocol'
import type { AccountState } from '@deepseek-ai/dsh-deepseek-account/types'

declare module '@deepseek-ai/dsh-typert-protocol' {
  interface TypertRemoteNamespace$6163636f756e74 {
    getState: () => Promise<RemoteResult<AccountState>>
    setKey: (key: string) => Promise<RemoteResult<null>>
    clearKey: () => Promise<RemoteResult<null>>
    watch: (signal?: AbortSignal) => RemoteStreamHandle<AccountState, never>
  }
  interface TypertRemoteMap {
    'account/getState': TypertRemoteNamespace$6163636f756e74['getState']
    'account/setKey': TypertRemoteNamespace$6163636f756e74['setKey']
    'account/clearKey': TypertRemoteNamespace$6163636f756e74['clearKey']
    'account/watch': TypertRemoteNamespace$6163636f756e74['watch']
  }
  interface TypertRemoteNamespaceMap { account: TypertRemoteNamespace$6163636f756e74 }
}

export declare const TYPERT_REMOTE: TypertRemoteInfo
export default TYPERT_REMOTE
