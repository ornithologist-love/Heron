import { z } from 'zod'
import { createTypertRemoteInfo } from '@deepseek-ai/dsh-typert-protocol/remote-info'

const amount = z.string()
const state = z.object({
  configured: z.boolean(), code: z.string().nullable(), notice: z.string().nullable(),
  balance: z.object({ isAvailable: z.boolean(), balanceInfos: z.array(z.object({
    currency: z.enum(['CNY', 'USD']), totalBalance: amount, grantedBalance: amount, toppedUpBalance: amount,
  })) }).nullable(),
})
const codec = (typeSymbol, schema) => ({ mode: 'strict', typeSymbol, create: () => schema })
const stateCodec = codec('AccountState', state)
const keyCodec = codec('string', z.string())
const empty = codec('null', z.null())
const method = (result, parameters = []) => ({ service: 'deepseekAccount', invocation: { kind: 'direct' }, parameters, result })

export const TYPERT_REMOTE = createTypertRemoteInfo({
  package: '@deepseek-ai/dsh-deepseek-account',
  methods: {
    'account/getState': method(stateCodec),
    'account/setKey': method(empty, [{ name: 'key', source: 'json', codec: keyCodec, strictCodec: keyCodec }]),
    'account/clearKey': method(empty),
    'account/watch': { ...method(stateCodec), mode: 'stream', cancellation: { parameter: 'signal' } },
  },
}, z)
export default TYPERT_REMOTE
