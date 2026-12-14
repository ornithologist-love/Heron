import { createHash } from 'node:crypto'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { isDeepStrictEqual } from 'node:util'
import { parse as parseToml, stringify as stringifyToml } from 'smol-toml'

const isAgent = id => ['codex', 'cursor', 'agy'].includes(id)

const validName = /^[a-z0-9][a-z0-9_. -]{0,119}$/i
const hash = value => createHash('sha256').update(value).digest('hex')
const absent = error => error.code === 'ENOENT'
const keys = row => row && typeof row === 'object' && !Array.isArray(row) ? Object.entries(row) : []
const absolute = (value, fallback) => typeof value === 'string' && path.isAbsolute(value) ? path.resolve(value) : fallback

export function agentLocations(home = os.homedir(), env = process.env) {
  const codex = absolute(env.CODEX_HOME, path.join(home, '.codex'))
  const cursor = absolute(env.CURSOR_CONFIG_DIR, path.join(home, '.cursor'))
  const agy = path.join(home, '.gemini')
  return {
    codex: {
      skills: [path.join(codex, 'skills'), path.join(home, '.agents', 'skills')],
      mcp: path.join(codex, 'config.toml'), key: 'mcp_servers',
      parse: parseToml, stringify: stringifyToml,
    },
    cursor: { skills: [path.join(cursor, 'skills')], mcp: path.join(cursor, 'mcp.json'), key: 'mcpServers' },
    agy: {
      skills: [path.join(agy, 'config', 'skills'), path.join(agy, 'antigravity-cli', 'skills'), path.join(agy, 'skills')],
      mcp: path.join(agy, 'config', 'mcp_config.json'), key: 'mcpServers',
    },
  }
}

async function list(dir) {
  try { return await fs.readdir(dir, { withFileTypes: true }) }
  catch (error) { if (absent(error)) return []; throw error }
}

async function regularFile(file) {
  const stat = await fs.lstat(file).catch(error => { if (absent(error)) return null; throw error })
  if (stat && !stat.isFile()) throw Error('检测到链接或非普通文件')
  return stat
}

async function skillTree(directory, root = directory) {
  const files = []
  for (const entry of (await list(directory)).sort((a, b) => a.name.localeCompare(b.name))) {
    if (entry.name === '.git') continue
    const file = path.join(directory, entry.name)
    if (entry.isDirectory()) {
      files.push(...await skillTree(file, root))
    } else {
      if (!entry.isFile()) throw Error('Skill 包含符号链接或非普通文件')
      const stat = await regularFile(file)
      if (!stat) throw Error('Skill 文件在扫描期间发生变更')
      files.push({ file, name: path.relative(root, file), time: stat.mtime.getTime(), size: stat.size })
    }
  }
  return files
}

async function scanSkills(locations) {
  const found = new Map()
  for (const root of locations.skills) {
    for (const entry of await list(root)) {
      if (!entry.isDirectory() || !validName.test(entry.name) || entry.name.endsWith('.')) continue
      const directory = path.join(root, entry.name)
      if (!await regularFile(path.join(directory, 'SKILL.md')).catch(() => null)) continue
      const files = await skillTree(directory).catch(() => null)
      if (!files?.length) continue
      const time = Math.max(...files.map(file => file.time))
      const revision = hash(JSON.stringify(files.map(({ name, time, size }) => [name, time, size])))
      const identity = entry.name.toLowerCase()
      if (!found.has(identity) || found.get(identity).time < time) {
        found.set(identity, { name: entry.name, directory, realDirectory: await fs.realpath(directory), files, time, revision })
      }
    }
  }
  return found
}

async function readMcp(location) {
  const stat = await regularFile(location.mcp)
  const text = stat ? await fs.readFile(location.mcp, 'utf8') : ''
  const config = text ? (location.parse ?? JSON.parse)(text.replace(/^\uFEFF/, '')) : {}
  if (!config || typeof config !== 'object' || Array.isArray(config)) throw Error('MCP 配置文件必须是对象')
  const table = Object.getOwnPropertyDescriptor(config, location.key)?.value ?? {}
  if (!table || typeof table !== 'object' || Array.isArray(table)) throw Error('MCP 服务表格式无效')
  const time = stat?.mtime.getTime() ?? null
  return { config, rows: new Map(Object.entries(table)), time, revision: hash(JSON.stringify([time, text])) }
}

function transport(row, target) {
  const isText = value => typeof value === 'string' && value.length > 0
  if (isText(row?.command)) {
    if (row.args !== undefined && (!Array.isArray(row.args) || !row.args.every(arg => typeof arg === 'string'))) return null
    const result = { command: row.command }
    if (row.args?.length) result.args = row.args
    if (isText(row.cwd) && target === 'codex') result.cwd = row.cwd
    if (target === 'codex' && Array.isArray(row.env_vars) && row.env_vars.every(isText)) result.env_vars = row.env_vars
    return result
  }
  const address = row?.httpUrl ?? row?.url ?? row?.serverUrl
  const url = typeof address === 'string' ? URL.parse(address) : null
  if (!url || !['http:', 'https:'].includes(url.protocol) || url.username || url.password) return null
  // Remote tokens sometimes live in a query string rather than a header.
  if (url.search) return null
  return { [target === 'agy' ? 'httpUrl' : 'url']: url.href }
}

function credentialFields(row) {
  return keys(row).some(([key, value]) => /^(env|headers|http_headers|env_http_headers|bearer_token_env_var|oauth.*)$/i.test(key)
    && value && (typeof value !== 'object' || keys(value).length))
}

function newer(source, destination) {
  return destination === null ? 'source' : source > destination ? 'source' : source < destination ? 'destination' : 'same'
}

async function readPair(locations, source, destination, kind) {
  if (!isAgent(source) || !isAgent(destination) || source === destination) throw Error('请选择不同的来源和目标')
  const a = locations[source], b = locations[destination]
  if (kind === 'skills') {
    const [src, dst] = await Promise.all([scanSkills(a), scanSkills(b)])
    const rows = [...src].map(([key, entry]) => {
      const peer = dst.get(key)
      const equivalent = entry.realDirectory === peer?.realDirectory
      return { key, name: entry.name, sourceTime: entry.time, destinationTime: peer?.time ?? null,
        newest: newer(entry.time, peer?.time ?? null), transferable: !equivalent, equivalent,
        revision: hash(JSON.stringify([entry.realDirectory, entry.revision, peer?.realDirectory, peer?.revision])) }
    })
    return { rows, src, dst, target: b }
  }
  if (kind !== 'mcp') throw Error('未知迁移类型')
  const [src, dst] = await Promise.all([readMcp(a), readMcp(b)])
  const rows = [...src.rows].filter(([name]) => validName.test(name)).map(([key, row]) => {
    const peer = dst.rows.get(key)
    const destinationTime = dst.rows.has(key) ? dst.time : null
    const portable = transport(row, destination)
    const equivalent = portable !== null && isDeepStrictEqual(portable, transport(peer, destination))
    return { key, name: key, sourceTime: src.time, destinationTime, newest: newer(src.time, destinationTime),
      transferable: portable !== null && !equivalent, equivalent, needsCredentials: credentialFields(row) || credentialFields(peer),
      revision: hash(JSON.stringify([key, src.revision, dst.revision])) }
  })
  return { rows, src, dst, target: b }
}

export async function previewMigration(options, locations = agentLocations()) {
  return (await readPair(locations, options.source, options.destination, options.kind)).rows
}

async function replaceSkill(source, directory) {
  const parent = path.dirname(directory)
  await fs.mkdir(parent, { recursive: true })
  const temporary = await fs.mkdtemp(path.join(parent, '.heron-ai-migrate-'))
  const staged = path.join(temporary, 'new')
  const old = path.join(temporary, 'current')
  let moved = false
  let committed = false
  try {
    for (const entry of source.files) {
      const output = path.join(staged, entry.name)
      await fs.mkdir(path.dirname(output), { recursive: true })
      await fs.copyFile(entry.file, output)
      await fs.utimes(output, new Date(entry.time), new Date(entry.time))
    }
    const existing = await fs.lstat(directory).catch(error => { if (absent(error)) return null; throw error })
    if (existing && !existing.isDirectory()) throw Error('目标 Skill 位置被链接或文件占用')
    if (existing) { await fs.rename(directory, old); moved = true }
    await fs.rename(staged, directory)
    committed = true
  } finally {
    if (moved && !committed) await fs.rename(old, directory)
    await fs.rm(temporary, { recursive: true, force: true })
  }
}

async function saveMcp(location, pair, entries, target) {
  await fs.mkdir(path.dirname(location.mcp), { recursive: true })
  const table = new Map(pair.dst.rows)
  for (const entry of entries) {
    const next = transport(pair.src.rows.get(entry.key), target)
    const current = table.get(entry.key)
    // A changed command or endpoint must not inherit credentials for the old one.
    if (target === 'codex' && typeof current?.enabled === 'boolean') next.enabled = current.enabled
    table.set(entry.key, next)
  }
  const config = { ...pair.dst.config, [location.key]: Object.fromEntries(table) }
  const text = location.stringify ? location.stringify(config) : JSON.stringify(config, null, 2)
  const temporary = await fs.mkdtemp(path.join(path.dirname(location.mcp), '.heron-ai-migrate-'))
  const staged = path.join(temporary, 'mcp')
  try {
    await fs.writeFile(staged, text + '\n', { mode: 0o600, flag: 'wx' })
    if ((await readMcp(location)).revision !== pair.dst.revision) throw Error('目标 MCP 配置已改变，请重新预览')
    await fs.rename(staged, location.mcp)
  } finally {
    await fs.rm(temporary, { recursive: true, force: true })
  }
}

export async function applyMigration({ source, destination, kind, entries }, locations = agentLocations()) {
  if (!Array.isArray(entries) || entries.length === 0 || entries.length > 1000) throw Error('请选择要迁移的条目')
  const pair = await readPair(locations, source, destination, kind)
  const rows = new Map(pair.rows.map(row => [row.key, row]))
  const seen = new Set()
  for (const entry of entries) {
    const row = rows.get(entry.key)
    if (seen.has(entry.key) || !row?.transferable || row.revision !== entry.revision) {
      throw Error('所选条目已发生变化，请重新预览')
    }
    seen.add(entry.key)
  }
  if (kind === 'mcp') await saveMcp(pair.target, pair, entries, destination)
  else {
    for (const { key } of entries) {
      const skill = pair.src.get(key)
      const directory = pair.dst.get(key)?.directory ?? path.join(pair.target.skills[0], skill.name)
      await replaceSkill(skill, directory)
    }
  }
  return { applied: entries.length }
}
