import { execFile } from 'node:child_process'
import { promisify } from 'node:util'
import { cliVersion, commandInvocation, compareVersions, resolveCli } from '@common/agents/cli'

const exec = promisify(execFile)
const run = (program, args, options = {}) => exec(program, args, {
  timeout: 25_000, maxBuffer: 512 * 1024, windowsHide: true, ...options,
})

export const clampPercent = value => typeof value === 'number' && Number.isFinite(value)
  ? Math.max(0, Math.min(100, value)) : null

export const toIsoDate = value => {
  if (value === undefined || value === null || value === '') return null
  const numeric = Number(value)
  const ms = Number.isFinite(numeric) ? numeric * (numeric < 1e12 ? 1000 : 1) : Date.parse(value)
  return Number.isFinite(ms) && ms > 0 && ms <= 8.64e15 ? new Date(ms).toISOString() : null
}

export function earliestReset(metrics) {
  let best = null
  let bestMs = Infinity
  for (const metric of metrics ?? []) {
    if (!metric?.resetsAt) continue
    const ms = Date.parse(metric.resetsAt)
    if (Number.isFinite(ms) && ms < bestMs) {
      bestMs = ms
      best = metric.resetsAt
    }
  }
  return best
}

export function parseAgyUsage(stdout) {
  for (const line of String(stdout ?? '').split(/\r?\n/)) {
    let data
    try { data = JSON.parse(line) } catch { continue }
    if (data?.status !== 'SUCCESS' || data.command?.name !== 'usage' || !Array.isArray(data.command.data?.groups)) continue
    const metrics = data.command.data.groups.flatMap(group => (Array.isArray(group?.buckets) ? group.buckets : []).flatMap(bucket => {
      if (!bucket || bucket.disabled === true) return []
      const remaining = clampPercent(typeof bucket.remaining_fraction === 'number' ? bucket.remaining_fraction * 100 : null)
      if (remaining === null) return []
      const window = bucket.window === 'weekly' ? '每周' : bucket.window === '5h' ? '5h'
        : (bucket.name || bucket.window)
      return [{
        kind: 'percent',
        label: [group.name, window].filter(Boolean).join(' · ') || '额度',
        usedPercent: Math.round(100 - remaining),
        resetsAt: toIsoDate(bucket.reset_time),
      }]
    }))
    return {
      state: 'ready',
      resetsAt: earliestReset(metrics),
      metrics,
    }
  }
  return { state: 'unavailable', note: 'AGY 未返回额度，请先确认本机已登录 AGY' }
}

async function readAgy() {
  const file = await resolveCli('agy')
  if (!file) return { state: 'unavailable', note: '未检测到本机安装 Antigravity CLI（agy）' }
  const env = { ...process.env, AGY_CLI_DISABLE_AUTO_UPDATE: 'true' }
  const runAgy = (args, options) => {
    const command = commandInvocation(file, args)
    return run(command.file, command.args, { env, windowsVerbatimArguments: command.windowsVerbatimArguments, ...options })
  }
  let versionOut
  try {
    const result = await runAgy(['--version'], { timeout: 4000 })
    versionOut = result.stdout + '\n' + result.stderr
  } catch {
    return { state: 'unavailable', note: '无法调用本机 Antigravity CLI' }
  }
  const version = cliVersion(versionOut)
  if (!version || compareVersions(version.split('-')[0], '1.1.11') < 0) {
    return { state: 'unavailable', note: '需要 Antigravity 1.1.11 或更新版本才能读取额度' }
  }
  try {
    const { stdout } = await runAgy(['-p', '/usage', '--output-format', 'json', '--print-timeout', '20s'])
    return parseAgyUsage(stdout)
  } catch {
    return { state: 'unavailable', note: 'Antigravity 额度读取失败，请检查登录状态' }
  }
}

// Read the current Windows user's Cursor CLI token via DPAPI over a private pipe.
const CURSOR_CLI_SECRET = String.raw`
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Security
$root = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Cursor'
$authJson = Join-Path $root 'auth.json'
if (-not (Test-Path -LiteralPath $authJson)) { exit 3 }
$marker = Get-Content -Raw -LiteralPath $authJson | ConvertFrom-Json
if ($marker.accessToken) {
  [Console]::Write($marker.accessToken)
} else {
  $dpapiPath = Join-Path $root 'auth.dpapi'
  if (-not (Test-Path -LiteralPath $dpapiPath)) { exit 3 }
  $wrapper = Get-Content -Raw -LiteralPath $dpapiPath | ConvertFrom-Json
  if ($wrapper.version -ne 1) { throw 'Unsupported login format' }
  $bytes = [Security.Cryptography.ProtectedData]::Unprotect(
      [Convert]::FromBase64String($wrapper.dpapi), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
  $secret = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
  [Console]::Write($secret.accessToken)
}
`

export function parseCursorUsage(summary) {
  const resetsAt = toIsoDate(summary?.billingCycleEnd)
  const pools = summary?.individualUsage ?? {}
  const planPool = pools.plan?.enabled === false && pools.overall?.enabled === true
    ? pools.overall : pools.plan ?? pools.overall ?? summary?.planUsage
  const metrics = []
  const number = value => typeof value === 'string' && value.trim() ? Number(value) : value
  const percent = value => clampPercent(number(value))
  const ratio = pool => {
    const used = number(pool?.used), limit = number(pool?.limit)
    return Number.isFinite(used) && Number.isFinite(limit) && limit > 0 ? percent(used / limit * 100) : null
  }
  const add = (label, value) => {
    if (value !== null) metrics.push({ kind: 'percent', label, usedPercent: value, resetsAt })
  }
  if (planPool?.enabled !== false) {
    add('Cursor Models', percent(planPool?.autoPercentUsed))
    add('Other Models', percent(planPool?.apiPercentUsed))
  }
  if (pools.onDemand?.enabled === true) {
    const used = ratio(pools.onDemand) ?? percent(pools.onDemand.totalPercentUsed)
    if (used !== null) add('On-demand', used)
    else if (Number.isFinite(number(pools.onDemand.used))) {
      metrics.push({ kind: 'amount', label: 'On-demand', used: number(pools.onDemand.used) / 100,
        limit: null, unit: 'US$', format: 'usd', resetsAt })
    }
  }
  if (planPool?.enabled !== false) {
    add('套餐', percent(planPool?.totalPercentUsed) ?? ratio(planPool))
  }
  const plan = typeof summary?.membershipType === 'string' && summary.membershipType
    ? summary.membershipType[0].toUpperCase() + summary.membershipType.slice(1)
    : undefined
  return {
    state: 'ready',
    plan,
    resetsAt,
    unlimited: summary?.isUnlimited === true && metrics.length === 0,
    metrics,
  }
}

async function readCursor() {
  if (process.platform !== 'win32') {
    return { state: 'unavailable', note: '当前仅支持读取 Windows 本机 Cursor CLI 登录' }
  }
  let token
  try {
    const result = await run('powershell.exe', [
      '-NoLogo', '-NoProfile', '-NonInteractive', '-EncodedCommand',
      Buffer.from(CURSOR_CLI_SECRET, 'utf16le').toString('base64'),
    ], { timeout: 6000 })
    token = result.stdout.trim()
  } catch {
    return { state: 'unavailable', note: '未检测到本机 Cursor CLI 登录，可先运行 cursor-agent login' }
  }
  if (!token) {
    return { state: 'unavailable', note: '未检测到本机 Cursor CLI 登录，可先运行 cursor-agent login' }
  }
  let claims
  try {
    if (!/^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/.test(token)) throw Error('invalid')
    claims = JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString())
    if (typeof claims.sub !== 'string' || !claims.sub || claims.exp * 1000 <= Date.now()) throw Error('expired')
  } catch {
    return { state: 'unavailable', note: 'Cursor CLI 登录已过期，请重新登录' }
  }
  const origin = 'https://cursor.com'
  const headers = {
    Accept: 'application/json',
    Origin: origin,
    Referer: origin + '/dashboard',
    Cookie: 'WorkosCursorSessionToken=' + encodeURIComponent(claims.sub) + '%3A%3A' + token,
  }
  const fetchUsage = (endpoint, options) => fetch(origin + endpoint, {
    headers, redirect: 'error', signal: AbortSignal.timeout(10_000), ...options,
  })
  const response = await fetchUsage('/api/usage-summary')
  if (!response.ok) {
    return { state: 'error', note: `Cursor 额度查询失败（HTTP ${response.status}）` }
  }
  const summary = await response.json()
  const parsed = parseCursorUsage(summary)
  if (parsed.metrics.length || parsed.unlimited) return parsed
  const period = await fetchUsage('/api/dashboard/get-current-period-usage', {
    method: 'POST', body: '{}', headers: { ...headers, 'Content-Type': 'application/json' },
  })
  return period.ok ? parseCursorUsage(await period.json()) : parsed
}

export function createAcpQuotaProviders() {
  return [
    {
      id: 'agy',
      name: 'Antigravity',
      icon: 'antigravity',
      order: 30,
      config: {
        title: '管理 Antigravity 账户',
        description: '额度来自本机 agy 当前登录的账号。在本机终端运行 agy acp --login，完成登录或切换账号后刷新额度。',
      },
      read: readAgy,
    },
    {
      id: 'cursor',
      name: 'Cursor',
      icon: 'cursor',
      order: 40,
      read: readCursor,
    },
  ]
}
