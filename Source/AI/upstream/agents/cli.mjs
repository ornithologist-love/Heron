import { execFile } from 'node:child_process'
import { constants } from 'node:fs'
import { access, mkdtemp, readdir, realpath, rm, stat, writeFile } from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { promisify } from 'node:util'

const exec = promisify(execFile)
const windows = process.platform === 'win32'
const home = os.homedir()
const agentCommands = {
  codex: ['codex'],
  cursor: ['cursor-agent', 'agent'],
  agy: ['agy'],
}
export const agentIds = Object.keys(agentCommands)
export const isAgent = id => Object.hasOwn(agentCommands, id)
const npmLatest = 'https://registry.npmjs.org/@openai%2fcodex/latest'
const acpRegistry = 'https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json'
const agyManifests = 'https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests'

function folders(id) {
  const local = process.env.LOCALAPPDATA
  const appData = process.env.APPDATA
  const extras = [
    path.join(home, '.local', 'bin'),
    ...(windows && appData ? [path.join(appData, 'npm')] : []),
    ...(windows && local && id === 'agy' ? [path.join(local, 'agy', 'bin'), path.join(local, 'Google', 'antigravity-cli')] : []),
    ...(windows && local && id === 'cursor' ? [path.join(local, 'cursor-agent')] : []),
    ...(windows && local && id === 'codex' ? [path.join(local, 'Programs', 'OpenAI', 'Codex', 'bin')] : []),
    ...(windows && id === 'agy' && process.env.ProgramFiles ? [path.join(process.env.ProgramFiles, 'Google', 'antigravity-cli')] : []),
  ]
  return [...new Set([...(process.env.PATH ?? '').split(path.delimiter).map(part => part.replace(/^"|"$/g, '')), ...extras].filter(path.isAbsolute))]
}

async function executable(file) {
  try {
    if (!(await stat(file)).isFile()) return false
    await access(file, constants.X_OK)
    return true
  } catch { return false }
}

async function resolveCodexPackage(folder) {
  const scope = path.join(folder, 'node_modules', '@openai')
  const pkg = 'codex-win32-' + process.arch
  for (const vendor of [path.join(scope, 'codex', 'node_modules', '@openai', pkg, 'vendor'),
    path.join(scope, pkg, 'vendor'), path.join(scope, 'codex', 'vendor')]) {
    const targets = await readdir(vendor).catch(error => {
      if (error.code === 'ENOENT' || error.code === 'ENOTDIR') return []
      throw error
    })
    for (const target of targets) {
      for (const relative of ['bin/codex.exe', 'codex/codex.exe']) {
        const file = path.join(vendor, target, relative)
        if (await executable(file)) return file
      }
    }
  }
}

export async function resolveCli(id) {
  if (!isAgent(id)) throw Error('未知 Agent')
  for (const folder of folders(id)) {
    for (const name of agentCommands[id]) {
      const names = windows ? [name + '.exe', name + '.cmd'] : [name]
      for (const candidate of names) {
        const file = path.join(folder, candidate)
        if (!await executable(file)) continue
        if (id === 'codex' && windows && candidate.endsWith('.cmd')) {
          const native = await resolveCodexPackage(folder)
          if (native) return native
        }
        return file
      }
    }
  }
}

export function commandInvocation(file, args) {
  if (!windows || !/\.(?:cmd|bat)$/i.test(file)) return { file, args }
  if (/[%"!&|<>^\r\n]/.test(file) || args.some(arg => !/^\/?[-\w]+(?:=[-\w]+)?$/.test(arg))) {
    throw Error('此 CLI 启动器路径或参数无法通过 Windows 命令解释器运行')
  }
  return {
    file: path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'cmd.exe'),
    args: ['/d', '/s', '/c', `""${file}" ${args.join(' ')}"`],
    windowsVerbatimArguments: true,
  }
}

async function run(file, args, timeout) {
  const invocation = commandInvocation(file, args)
  const result = await exec(invocation.file, invocation.args, {
    timeout, windowsHide: true, windowsVerbatimArguments: invocation.windowsVerbatimArguments,
    maxBuffer: 1024 * 1024,
    env: { ...process.env, AGY_CLI_DISABLE_AUTO_UPDATE: 'true' },
  })
  return result.stdout + '\n' + result.stderr
}

export function cliVersion(output) {
  return output.match(/\bv?(\d+(?:\.\d+){2}(?:-[A-Za-z0-9.-]+)?)\b/i)?.[1] ?? null
}

export function compareVersions(left, right) {
  const [, lv, lp] = /^(\d+\.\d+\.\d+)(?:-(.+))?$/.exec(left)
  const [, rv, rp] = /^(\d+\.\d+\.\d+)(?:-(.+))?$/.exec(right)
  const a = lv.split('.').map(Number), b = rv.split('.').map(Number)
  for (let index = 0; index < 3; index++) if (a[index] !== b[index]) return a[index] - b[index]
  if (!lp || !rp) return Number(!lp) - Number(!rp)
  return lp.localeCompare(rp, 'en', { numeric: true })
}

const releaseCache = new Map()
async function versionFrom(url, select) {
  const response = await fetch(url, { signal: AbortSignal.timeout(8000) })
  if (!response.ok) throw Error('版本查询失败')
  const version = select(await response.json())
  return typeof version === 'string' ? cliVersion(version) : null
}

async function latestVersion(id, force) {
  const previous = releaseCache.get(id)
  if (!force && previous && Date.now() < previous.expires) return previous.value
  const cpu = { x64: 'amd64', arm64: 'arm64' }[process.arch]
  const platform = { win32: 'windows', darwin: 'darwin', linux: 'linux' }[process.platform]
  const musl = process.platform === 'linux' && !process.report?.getReport()?.header?.glibcVersionRuntime
  const query = id === 'codex' ? versionFrom(npmLatest, data => data.version)
    : id === 'cursor' ? versionFrom(acpRegistry, data => data.agents?.find(agent => agent.id === 'cursor')?.version)
      : cpu && platform ? versionFrom(`${agyManifests}/${platform}_${cpu}${musl ? '_musl' : ''}.json`, data => data.version)
        : Promise.resolve(null)
  const value = query.catch(() => null)
  const cached = { expires: Date.now() + 15 * 60_000, value }
  releaseCache.set(id, cached)
  void value.then(version => { if (!version && releaseCache.get(id) === cached) cached.expires = Date.now() + 30_000 })
  return value
}

export async function checkAgent(id, { releases = true, force = false } = {}) {
  const file = await resolveCli(id)
  const [installedVersion, latest] = await Promise.all([
    file ? run(file, ['--version'], 10_000).then(cliVersion, () => null) : null,
    releases ? latestVersion(id, force) : null,
  ])
  const version = id === 'cursor' ? installedVersion?.split('-')[0] ?? null : installedVersion
  return { id, installed: Boolean(file), version, latest,
    updateAvailable: Boolean(version && latest && compareVersions(version, latest) < 0) }
}

const installers = {
  codex: ['https://chatgpt.com/codex/install.sh', 'https://chatgpt.com/codex/install.ps1'],
  cursor: ['https://cursor.com/install', 'https://cursor.com/install?win32=true'],
  agy: ['https://antigravity.google/cli/install.sh', 'https://antigravity.google/cli/install.ps1'],
}

async function officialInstaller(id) {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'heron-ai-agent-installer-'))
  try {
    const url = installers[id][Number(windows)]
    const response = await fetch(url, { signal: AbortSignal.timeout(30_000) })
    if (!response.ok) throw Error('官方安装脚本下载失败')
    const script = await response.text()
    if (!script || /^\s*<(?:!doctype|html)/i.test(script) || script.length > 1024 * 1024) throw Error('官方安装端点未返回有效脚本')
    const file = path.join(dir, windows ? 'install.ps1' : 'install.sh')
    await writeFile(file, script, { mode: 0o700, flag: 'wx' })
    if (!windows) await run(id === 'codex' ? '/bin/sh' : '/bin/bash', [file], 5 * 60_000)
    else {
      const powershell = path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
      await run(powershell, ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', file], 5 * 60_000)
    }
  } finally {
    await rm(dir, { recursive: true, force: true })
  }
}

async function installCodex() {
  for (const folder of folders('codex')) {
    const npm = path.join(folder, 'node_modules', 'npm', 'bin', 'npm-cli.js')
    if (await executable(npm)) return run(process.execPath, [npm, 'install', '-g', '@openai/codex@latest'], 5 * 60_000)
    if (!windows && await executable(path.join(folder, 'npm'))) {
      return run(path.join(folder, 'npm'), ['install', '-g', '@openai/codex@latest'], 5 * 60_000)
    }
  }
  throw Error('安装 Codex 需要系统已安装 Node.js 和 npm')
}

export async function installOrUpdate(id) {
  const file = await resolveCli(id)
  if (file) {
    // Keep the binary's installation channel when the CLI manages its own updates.
    try { await run(file, ['update'], 5 * 60_000) }
    catch (error) {
      if (id !== 'codex' || !/unrecognized subcommand|unknown command/i.test(error.stderr ?? '')) throw error
      const resolved = await realpath(file)
      const npmSource = resolved.replaceAll('\\', '/').includes('/node_modules/@openai/')
      if (!npmSource) throw Error('请使用安装此 Codex 的包管理器更新')
      await installCodex()
    }
  } else await officialInstaller(id)

  const state = await checkAgent(id, { force: true })
  if (!state.version) throw Error('安装程序已退出，重新检测仍未找到可运行的 CLI')
  return state
}
