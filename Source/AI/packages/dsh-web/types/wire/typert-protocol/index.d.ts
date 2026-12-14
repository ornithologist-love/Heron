// Generated client declarations augment the protocol entry. Keep the browser implementation separate.
export * from '../../../wire/typert-protocol/index.ts'
export type * from './types.ts'

import type { TypertResourceId, TypertResourceKind, TypertResourceMap } from './types.ts'

/** Client access checks address either the global resource or an identified resource. */
export type RemoteAccessResourceKind = 'global' | TypertResourceKind
export type RemoteAccessResource =
  | { readonly kind: 'global' }
  | {
    [Kind in TypertResourceKind]: { readonly kind: Kind; readonly id: TypertResourceId<TypertResourceMap[Kind]> }
  }[TypertResourceKind]
export type RemoteAccessResourceOf<K extends RemoteAccessResourceKind> = Extract<RemoteAccessResource, { readonly kind: K }>
