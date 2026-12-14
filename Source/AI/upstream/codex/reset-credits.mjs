import { createHash } from 'node:crypto'
import { readFile } from 'node:fs/promises'
import { homedir } from 'node:os'
import { join } from 'node:path'

const endpoint = 'https://chatgpt.com/backend-api/wham/rate-limit-reset-credits'

async function login() {
  const home = process.env.CODEX_HOME || join(homedir(), '.codex')
  const { tokens } = await readFile(join(home, 'auth.json'), 'utf8').then(JSON.parse).catch(() => ({}))
  if (typeof tokens?.access_token !== 'string' || !tokens.access_token) throw new Error('请先登录 Codex ChatGPT 账号')
  const headers = { Authorization: `Bearer ${tokens.access_token}`, 'OpenAI-Beta': 'codex-1' }
  if (tokens.account_id) headers['ChatGPT-Account-Id'] = tokens.account_id
  const identity = createHash('sha256').update(tokens.access_token).digest('hex')
  return { headers, identity }
}

function expiry(value) {
  if (value === null || value === undefined || value === '') return null
  const numeric = Number(value)
  const ms = Number.isFinite(numeric) ? numeric * (numeric < 1e12 ? 1000 : 1) : Date.parse(value)
  return Number.isFinite(ms) && ms > 0 && ms <= 8.64e15 ? new Date(ms).toISOString() : null
}

export function normalizeResetCredits(raw) {
  if (!raw) return null
  const available = Array.isArray(raw.credits) ? raw.credits.filter(credit => credit?.status?.toLowerCase() === 'available') : null
  const count = raw.availableCount ?? raw.available_count ?? available?.length
  if (!Number.isFinite(count)) return null
  const expiries = (available ?? []).map(credit => expiry(credit.expiresAt ?? credit.expires_at)).filter(Boolean).sort()
  return { availableCount: Math.max(0, Math.floor(count)), nextExpiresAt: expiry(raw.nextExpiresAt) ?? expiries[0] ?? null }
}

export function createCodexResetCredits() {
  let shownIdentity
  return {
    async read(rpc) {
      shownIdentity = undefined
      try {
        const { headers, identity } = await login()
        const response = await fetch(endpoint, { headers, redirect: 'error', signal: AbortSignal.timeout(8_000) })
        if (!response.ok) {
          await response.body?.cancel()
          return normalizeResetCredits(rpc)
        }
        const credits = normalizeResetCredits(await response.json())
        if (credits?.availableCount > 0) shownIdentity = identity
        return credits && { ...credits, canRedeem: shownIdentity !== undefined }
      } catch {
        return normalizeResetCredits(rpc)
      }
    },
    async redeem(requestId) {
      const { headers, identity } = await login()
      if (identity !== shownIdentity) throw new Error('请先刷新额度，确认当前账号还有可用的重置次数')
      shownIdentity = undefined
      const response = await fetch(`${endpoint}/consume`, {
        method: 'POST', headers: { ...headers, 'Content-Type': 'application/json' },
        body: JSON.stringify({ redeem_request_id: requestId }),
        redirect: 'error', signal: AbortSignal.timeout(30_000),
      })
      if (!response.ok) {
        await response.body?.cancel()
        throw new Error(`Codex 重置失败（HTTP ${response.status}），请刷新后核对剩余次数`)
      }
      switch ((await response.json()).code) {
        case 'reset': return '已重置 Codex 额度'
        case 'nothing_to_reset': return '当前额度无需重置'
        case 'no_credit': return '当前没有可用的重置次数'
        case 'already_redeemed': return '本次重置请求已处理'
        default: throw new Error('无法确认重置结果，请刷新后核对剩余次数')
      }
    },
  }
}
