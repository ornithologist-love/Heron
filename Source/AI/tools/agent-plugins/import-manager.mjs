import os from 'node:os'
import fs from 'node:fs/promises'
import path from 'node:path'
import { readAgentPlugin } from './manifest.mjs'
import { normalizeAgentPluginSource, resolveAgentPluginCandidate } from './import-adapters.mjs'
import { AgentPluginImportError, copyAgentPluginDirectory, extractAgentPluginZip, MAX_AGENT_PLUGIN_ZIP } from './import-files.mjs'

const fail = message => { throw new AgentPluginImportError(message) }
const hasOwn = (record, key) => record && Object.hasOwn(record, key)
const json = async file => JSON.parse((await fs.readFile(file, 'utf8')).replace(/^\uFEFF/, ''))
const save = (file, value) => fs.writeFile(file, JSON.stringify(value, null, 2) + '\n')

async function archiveRoot(directory) {
  const entries = (await fs.readdir(directory, { withFileTypes: true }))
    .filter(entry => !['__MACOSX', '.DS_Store'].includes(entry.name))
  if (entries.length === 1 && entries[0].isDirectory()) {
    const nested = path.join(directory, entries[0].name)
    const markers = ['plugin.json', '.claude-plugin', '.codex-plugin', '.antigravity-plugin', 'mcp_config.json', 'config.toml']
    const found = await fs.readdir(nested)
    if (markers.some(marker => found.includes(marker))) return nested
  }
  return directory
}

async function localSource(input, staging, homeDir) {
  if (input.source) {
    return resolveAgentPluginCandidate(input.source, input.candidate, { homeDir })
  }
  let bytes = input.zipBytes
  if (!bytes) {
    if (typeof input.directory !== 'string' || !path.isAbsolute(input.directory)) fail('请选择本地插件目录或 ZIP 文件。')
    const stat = await fs.lstat(input.directory).catch(error => {
      if (error.code === 'ENOENT') fail('找不到指定的插件目录或 ZIP 文件。')
      throw error
    })
    if (stat.isDirectory()) return { directory: input.directory }
    if (!stat.isFile() || path.extname(input.directory).toLowerCase() !== '.zip') fail('请选择普通插件目录或 ZIP 文件。')
    if (stat.size > MAX_AGENT_PLUGIN_ZIP) fail('ZIP 压缩包超过 16 MiB。')
    const file = await fs.open(input.directory, 'r')
    try {
      const bounded = Buffer.alloc(stat.size + 1)
      let offset = 0
      while (offset <= stat.size) {
        const { bytesRead } = await file.read(bounded, offset, bounded.length - offset, offset)
        if (!bytesRead) break
        offset += bytesRead
      }
      if (offset !== stat.size) fail('ZIP 文件在读取时发生变化，请重新预览。')
      bytes = bounded.subarray(0, offset)
    } finally { await file.close() }
  }
  const extracted = path.join(staging, 'extracted')
  await extractAgentPluginZip(bytes, extracted)
  return { directory: await archiveRoot(extracted) }
}

export async function validatePackage(directory, staging) {
  const diagnostics = []
  let plugin
  try {
    plugin = await readAgentPlugin(directory, () => path.join(staging, 'plugin-data'), {
      onDiagnostic: message => diagnostics.push(message),
    })
  } catch (error) {
    fail(error.message.startsWith('plugin.json') ? error.message : '无法读取标准 Agent Plugin 清单。')
  }
  const blocking = diagnostics.find(message => !message.startsWith('plugin.json ignores unknown field '))
  if (blocking) fail(blocking)
  return { plugin, diagnostics }
}

function summarizeArgs(args) {
  let previousHasValue = false
  return args.map(arg => {
    const sensitivity = /^-{1,2}[\w-]*(?:token|secret|password|api[-_]?key)(?:=|$)/i.exec(arg)
    const shorten = value => value.length > 512 ? value.slice(0, 512) + '…' : value
    const summary = previousHasValue ? '••••' : sensitivity && sensitivity[0].endsWith('=')
      ? sensitivity[0] + '••••' : shorten(arg.replace(/(Bearer )\S+/ig, '$1••••'))
    previousHasValue = sensitivity !== null && !sensitivity[0].endsWith('=')
    return summary
  })
}

export async function selectComponents(item, serverIds, skillNames) {
  const only = (all, selected, label) => {
    const choices = new Set(selected)
    if (choices.size !== selected.length || selected.some(key => !all.includes(key))) fail('所选' + label + '与预览不一致。')
    return choices
  }
  const allowedServers = only(item.preview.servers.map(server => server.id), serverIds, ' MCP')
  const allowedSkills = only(item.preview.skills.map(skill => skill.name), skillNames, '技能')
  if (!allowedServers.size && !allowedSkills.size && (item.preview.servers.length || item.preview.skills.length)) {
    fail('请至少选择一个 MCP 或技能。')
  }
  const manifestFile = path.join(item.directory, 'plugin.json')
  const manifest = await json(manifestFile)
  const extension = manifest.extensions?.['io.heron-ai']
  if (extension?.servers) {
    extension.servers = Object.fromEntries(Object.entries(extension.servers).filter(([id]) => allowedServers.has(id)))
  }
  if (Array.isArray(extension?.cards)) {
    extension.cards = extension.cards.map(card => ({ ...card, servers: card.servers.filter(id => allowedServers.has(id)) }))
      .filter(card => card.servers.length > 0)
  }
  await save(manifestFile, manifest)
  if (item.mcp) {
    item.mcp.mcpServers = Object.fromEntries(Object.entries(item.mcp.mcpServers).filter(([id]) => allowedServers.has(id)))
    await save(path.join(item.directory, 'mcp.json'), item.mcp)
  }
  for (const { name } of item.preview.skills) {
    if (!allowedSkills.has(name)) await fs.rm(path.join(item.directory, 'skills', name), { recursive: true })
  }
}

export async function stageAgentPlugin(input, staging, homeDir) {
  const source = await localSource(input, staging, homeDir)
  const directory = path.join(staging, 'package')
  const { format, warnings } = await normalizeAgentPluginSource(source.directory, directory, source)
  const { plugin, diagnostics } = await validatePackage(directory, staging)
  const mcp = await json(path.join(directory, 'mcp.json')).catch(error => {
    if (error.code !== 'ENOENT') throw error
  })
  const servers = plugin.servers.filter(server => server.entry).map(({ key: id, entry }) => {
    const row = hasOwn(mcp?.mcpServers, id) ? mcp.mcpServers[id] : undefined
    return entry.transport === 'stdio'
      ? { id, command: row.command, args: summarizeArgs(row.args ?? []) }
      : { id }
  })
  const preview = { name: plugin.name, format, servers, skills: plugin.skills.map(({ name }) => ({ name })),
    warnings: [...warnings, ...diagnostics] }
  return { staging, directory, preview, mcp }
}

// Work only on a private snapshot. The caller owns the preview until commit or discard.
export async function prepareAgentPlugin(input, { homeDir, output } = {}) {
  if (output !== undefined && !path.isAbsolute(output)) fail('请指定新的输出目录。')
  const parent = output ? path.dirname(output) : os.tmpdir()
  const staging = await fs.mkdtemp(path.join(parent, '.agent-plugin-import-'))
  let closed = false
  async function discard() {
    if (closed) return
    closed = true
    await fs.rm(staging, { recursive: true, force: true })
  }
  try {
    const item = await stageAgentPlugin(input, staging, homeDir)
    const { directory, preview } = item
    return {
      preview: structuredClone(preview),
      discard,
      async commit({ serverIds, skillNames, allowStdio }) {
        if (closed) fail('导入预览已过期，请重新选择文件。')
        const stdio = preview.servers.some(server => server.command && serverIds.includes(server.id))
        if (stdio && allowStdio !== true) fail('请先确认所选的 stdio 命令。')
        if (!output) fail('请指定新的输出目录。')
        try {
          await selectComponents(item, serverIds, skillNames)
          await validatePackage(directory, staging)
          const selected = path.join(staging, 'selected')
          await fs.mkdir(selected, { mode: 0o700 })
          await copyAgentPluginDirectory(directory, selected, {
            // Arbitrary package resources are needed only by selected stdio commands.
            filter: relative => stdio || /^(?:(?:assets|skills)(?:\/|$)|(?:plugin|mcp)\.json$|README\.md$|LICENSE(?:\.md)?$)/.test(relative),
          })
          const existing = await fs.lstat(output).catch(error => {
            if (error.code !== 'ENOENT') throw error
          })
          if (existing) fail('输出目录已存在，请选择新路径。')
          await fs.rename(selected, output)
        } finally { await discard() }
      },
    }
  } catch (error) {
    await discard()
    throw error
  }
}
