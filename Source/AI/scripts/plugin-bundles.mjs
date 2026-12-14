import fs from 'node:fs'
import path from 'node:path'
import { homedir } from 'node:os'
import { bundleFileIncluded } from './package-files.mjs'

export { bundleFileIncluded }

const agentPluginSchema = 'https://agent-plugins.org/schemas/1.0.0/plugin.schema.json'
const agentExtension = 'io.heron-ai'

export function readAgentBundle(directory) {
  const file = path.join(directory, 'plugin.json')
  if (!fs.existsSync(file)) return undefined
  const manifest = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''))
  if (manifest.$schema !== agentPluginSchema || typeof manifest.name !== 'string' || manifest.name.length > 64
    || !/^(?!.*(?:--|\.\.))[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?$/.test(manifest.name))
    throw Error('Invalid Agent Plugin bundle: ' + directory)
  const mcpFile = path.join(directory, 'mcp.json')
  const mcp = fs.existsSync(mcpFile) ? JSON.parse(fs.readFileSync(mcpFile, 'utf8').replace(/^\uFEFF/, '')) : undefined
  return { manifest, mcp }
}

const nameList = value => value === undefined || Array.isArray(value)
  && value.every(name => typeof name === 'string' && /^[A-Za-z0-9][A-Za-z0-9_.-]*$/.test(name))

const relativeList = value => value === undefined || Array.isArray(value)
  && value.every(name => typeof name === 'string' && name && !path.isAbsolute(name) && !name.split(/[\\/]/).includes('..'))

const bundlePlatforms = new Set(['win32', 'darwin', 'linux'])

function compositionEntry(entry) {
  if (typeof entry === 'string') return entry.trim() ? { path: entry } : undefined
  if (!entry || typeof entry !== 'object' || Array.isArray(entry) || typeof entry.path !== 'string' || !entry.path.trim()
    || Object.keys(entry).some(key => !['path', 'skills', 'mcpServers', 'excludeFiles', 'excludePlatforms'].includes(key))
    || !nameList(entry.skills) || !nameList(entry.mcpServers) || !relativeList(entry.excludeFiles)) return undefined
  if (entry.excludePlatforms !== undefined && (!Array.isArray(entry.excludePlatforms)
    || !entry.excludePlatforms.every(platform => bundlePlatforms.has(platform)))) return undefined
  return entry
}

// Composition is an explicit build input owned by the distributor, outside the
// public product. A plain build never discovers sibling repositories.
export function pluginBundleInputs(manifestFile, directories = [], { targetPlatform } = {}) {
  if (targetPlatform !== undefined && !bundlePlatforms.has(targetPlatform)) throw Error('Unsupported bundle platform: ' + targetPlatform)
  const platform = targetPlatform ?? process.platform
  const manifestFiles = new Set()
  const selections = new Map()
  let mcpSecretsFile
  if (manifestFile && directories.length) throw Error('Choose --bundle-manifest or --bundle-plugin, not both')
  if (manifestFile) {
    const active = new Set()
    const read = file => {
      file = path.resolve(file)
      if (active.has(file) || active.size >= 8) throw Error('Plugin composition inheritance cycle or excessive depth')
      active.add(file); manifestFiles.add(file)
      const manifest = JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''))
      const entries = Array.isArray(manifest.plugins) ? manifest.plugins.map(compositionEntry) : undefined
      if (manifest.version !== 1 || !entries || entries.includes(undefined)
        || manifest.extends !== undefined && (typeof manifest.extends !== 'string' || !manifest.extends.trim())
        || manifest.build !== undefined && (!manifest.build || typeof manifest.build !== 'object' || Array.isArray(manifest.build))
        || manifest.build?.mcpSecretsFile !== undefined && (typeof manifest.build.mcpSecretsFile !== 'string' || !manifest.build.mcpSecretsFile.trim()))
        throw Error('Invalid plugin composition manifest: ' + file)
      const inherited = manifest.extends ? read(path.resolve(path.dirname(file), manifest.extends)) : []
      if (manifest.build?.mcpSecretsFile !== undefined) {
        const filename = manifest.build.mcpSecretsFile
        mcpSecretsFile = filename.startsWith('~/')
          ? path.resolve(homedir(), filename.slice(2))
          : path.resolve(path.dirname(file), filename)
      }
      active.delete(file)
      const selected = entries.filter(entry => !entry.excludePlatforms?.includes(platform))
      return [...inherited, ...selected.map(entry => {
        const directory = path.resolve(path.dirname(file), entry.path)
        if (entry.skills || entry.mcpServers || entry.excludeFiles)
          selections.set(directory, { skills: entry.skills, mcpServers: entry.mcpServers, excludeFiles: entry.excludeFiles })
        return directory
      })]
    }
    directories = read(manifestFile)
  }
  const resolved = directories.map(directory => path.resolve(directory))
  const names = new Set()
  const nativeDirectories = []
  const agentDirectories = []
  const agentNames = new Set()
  for (const directory of resolved) {
    const agent = readAgentBundle(directory)
    if (agent) {
      const { manifest, mcp } = agent
      if (agentNames.has(manifest.name)) throw Error('Duplicate bundled Agent Plugin: ' + manifest.name)
      agentNames.add(manifest.name)
      agentDirectories.push(directory)
      const selection = selections.get(directory)
      if (selection) validateSelection(directory, manifest, selection, {
        ...mcp?.mcpServers, ...manifest.extensions?.[agentExtension]?.servers,
      })
      continue
    }
    const manifest = JSON.parse(fs.readFileSync(path.join(directory, 'package.json'), 'utf8'))
    const { content = {}, managed = {} } = manifest.heronAi ?? {}
    if (!/^[a-z0-9][a-z0-9._-]{0,63}$/.test(manifest.name ?? '') ||
      !nameList(managed.entrypoints) || !nameList(managed.web) || !relativeList(managed.assets) ||
      !Object.keys(content).length && !skillsRoot(manifest) && !managed.entrypoints?.length)
      throw Error('Invalid managed plugin: ' + directory)
    // Only explicitly selected browser files enter the DSH client graph.
    const required = [...Object.values(content), ...(managed.brand ? [managed.brand.logo] : []),
      ...(managed.web ?? []).flatMap(dir =>
      [dir + '/package.json', dir + '/client.js'])]
    for (const relative of required) {
      if (typeof relative !== 'string' || !relative || path.isAbsolute(relative)
        || relative.split(/[\\/]/).includes('..')) throw Error('Invalid required bundle input: ' + manifest.name)
      if (!fs.statSync(path.join(directory, relative), { throwIfNoEntry: false })?.isFile())
        throw Error('Missing required bundle input: ' + manifest.name + '/' + relative)
      if (!bundleFileIncluded(manifest, path.relative(directory, path.resolve(directory, relative))))
        throw Error('Required bundle input is excluded by files: ' + manifest.name + '/' + relative)
    }
    for (const relative of [skillsRoot(manifest), ...(managed.assets ?? [])].filter(Boolean)) {
      const full = path.resolve(directory, relative)
      const real = fs.realpathSync(full)
      const local = path.relative(fs.realpathSync(directory), real)
      if (!local || local.startsWith('..') || path.isAbsolute(local) ||
          !bundleFileIncluded(manifest, local, fs.statSync(full).isDirectory()))
        throw Error('Invalid managed plugin asset: ' + manifest.name)
    }
    if (names.has(manifest.name)) throw Error('Duplicate bundled plugin: ' + manifest.name)
    names.add(manifest.name)
    nativeDirectories.push(directory)
    const selection = selections.get(directory)
    if (selection) validateSelection(directory, manifest, selection)
  }
  return { directories: nativeDirectories, agentDirectories, manifestFiles, mcpSecretsFile, selections }
}

// The package declares where its skills live; a selection names only what exists.
export function skillsRoot(manifest) {
  if (manifest.$schema === agentPluginSchema) return 'skills'
  const root = manifest.heronAi?.skills
  if (root === undefined) return undefined
  if (typeof root !== 'string' || !root || path.isAbsolute(root) || root.split(/[\\/]/).includes('..'))
    throw Error('Invalid skills directory: ' + manifest.name)
  return root.replace(/[\\/]+$/, '')
}

function validateSelection(directory, manifest, { skills, mcpServers, excludeFiles }, agentServers) {
  for (const relative of excludeFiles ?? [])
    if (!fs.statSync(path.join(directory, relative), { throwIfNoEntry: false })?.isFile())
      throw Error('Excluded bundle file does not exist: ' + manifest.name + '/' + relative)
  if (skills) {
    const root = skillsRoot(manifest)
    if (!root) throw Error('Skill selection needs heronAi.skills in ' + manifest.name)
    for (const name of skills)
      if (!fs.statSync(path.join(directory, root, name, 'SKILL.md'), { throwIfNoEntry: false })?.isFile())
        throw Error('Selected skill does not exist: ' + manifest.name + '/' + name)
  }
  if (mcpServers) {
    const content = manifest.heronAi?.content?.['mcp-config.json']
    if (!content && !agentServers) throw Error('MCP selection needs heronAi.content mcp-config.json in ' + manifest.name)
    const servers = agentServers ?? JSON.parse(fs.readFileSync(path.join(directory, content), 'utf8')).mcpServers ?? {}
    for (const name of mcpServers)
      if (!Object.hasOwn(servers, name)) throw Error('Selected MCP server does not exist: ' + manifest.name + '/' + name)
  }
}

// Whether a package-relative path survives the composition's skill selection.
export function selectedFile(manifest, selection, relative) {
  if (selection?.excludeFiles?.some(file => path.normalize(file) === path.normalize(relative))) return false
  if (!selection?.skills) return true
  const parts = relative.split(/[\\/]/).filter(Boolean)
  const root = skillsRoot(manifest).split(/[\\/]/)
  if (parts.length <= root.length || root.some((part, index) => parts[index] !== part)) return true
  return selection.skills.includes(parts[root.length])
}

// The MCP servers of a package's config that the composition keeps.
export function selectedMcpServers(config, selection) {
  if (!selection?.mcpServers) return config
  return { ...config, mcpServers: Object.fromEntries(Object.entries(config.mcpServers ?? {})
    .filter(([name]) => selection.mcpServers.includes(name))) }
}

export function selectedAgentManifest(manifest, selection) {
  const extension = manifest.extensions?.[agentExtension]
  if (!selection?.mcpServers || !extension) return manifest
  const includesServer = key => selection.mcpServers.includes(key)
  const servers = extension.servers && Object.fromEntries(Object.entries(extension.servers).filter(([key]) => includesServer(key)))
  const cards = extension.cards?.map(card => ({ ...card, servers: card.servers.filter(includesServer) }))
    .filter(card => card.servers.length)
  return { ...manifest, extensions: { ...manifest.extensions, [agentExtension]: { ...extension, servers, cards } } }
}

// Drops, from the copied package's Markdown, every line that links to an
// excluded file, so trimming a reference never leaves a dangling link.
export function dropExcludedLinks(target, selection) {
  if (!selection?.excludeFiles?.length) return
  const excluded = new Set(selection.excludeFiles.map(file => path.resolve(target, file)))
  const visit = directory => {
    for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
      const file = path.join(directory, entry.name)
      if (entry.isDirectory()) { visit(file); continue }
      if (!entry.name.endsWith('.md')) continue
      const text = fs.readFileSync(file, 'utf8')
      const lines = text.split('\n')
      const kept = lines.filter(line => ![...line.matchAll(/\]\(([^)\s]+)\)/g)].some(([, link]) =>
        !/^[a-z]+:/i.test(link) && excluded.has(path.resolve(path.dirname(file), decodeURI(link.split('#')[0])))))
      if (kept.length !== lines.length) fs.writeFileSync(file, kept.join('\n'))
    }
  }
  visit(target)
}
