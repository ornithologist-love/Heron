import fs from 'node:fs/promises'
import { existsSync, lstatSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { createHash } from 'node:crypto'
import { spawnSync } from 'node:child_process'
import { buildReceipt } from './build-receipt.mjs'
import { payloadInputs } from './payload-inputs.mjs'
import { pluginBundleInputs, bundleFileIncluded, readAgentBundle, selectedAgentManifest, selectedFile, selectedMcpServers, dropExcludedLinks } from './plugin-bundles.mjs'
import { readMcpBuildInputs } from './mcp-build-inputs.mjs'
import { assertPublicPayload } from './public-payload.mjs'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const web = path.join(root, 'packages/dsh-web')
const args = process.argv.slice(2)
const options = new Map(), pluginDirectories = []
for (let i = 0; i < args.length; i += 2) {
  if (!['--output', '--web-output', '--bundle-plugin', '--bundle-manifest', '--target-platform'].includes(args[i]) || !args[i + 1]) throw Error('Usage: build.mjs [--output <app> | --web-output <directory>] [--bundle-manifest <composition.json> | --bundle-plugin <plugin directory>...] [--target-platform win32|darwin|linux]')
  if (args[i] === '--bundle-plugin') pluginDirectories.push(args[i + 1])
  else {
    if (options.has(args[i])) throw Error('Duplicate build option: ' + args[i])
    options.set(args[i], args[i + 1])
  }
}
const webOnly = options.has('--web-output')
if (webOnly && options.has('--output')) throw Error('Choose --output or --web-output, not both')
const targetPlatform = options.get('--target-platform')
const bundle = pluginBundleInputs(options.get('--bundle-manifest'), pluginDirectories, { targetPlatform })
const bundledPlugins = bundle.directories
const builtInAgentPlugins = ['linear-connector', 'notion-connector'].map(name => path.join(root, 'packages/agent-plugins', name))
const mcpBuildInputs = webOnly ? null : readMcpBuildInputs(bundledPlugins, bundle.mcpSecretsFile, bundle.selections)
const output = path.resolve(options.get('--web-output') ?? options.get('--output') ?? path.join(root, 'dist/app'))
const host = path.join(output, 'AIHost')
const cache = path.join(root, '.cache')
if (process.platform === 'win32') {
  // esbuild transfers large transforms through temporary files. Use the build's
  // own writable directory instead of the system Temp, where deletion can be
  // denied even though the transfer file was created successfully.
  const temporary = path.join(cache, 'tmp')
  await fs.mkdir(temporary, { recursive: true })
  process.env.TEMP = temporary
  process.env.TMP = temporary
}
const within = (parent, child) => { const relative = path.relative(parent, child); return relative === '' || (!relative.startsWith('..') && !path.isAbsolute(relative)) }
if ([path.join(root, 'packages'), path.join(root, 'scripts'), path.join(root, 'node_modules'), path.join(cache, 'ui')].some(directory => within(output, directory) || within(directory, output))) throw Error('Build output overlaps product sources or dependencies')

function run(file, argv, cwd = root, allowed = [0], env = process.env) {
  const result = spawnSync(file, argv, { cwd, env, stdio: 'inherit', windowsHide: true })
  if (result.error) throw result.error
  if (!allowed.includes(result.status)) throw Error(`${file} failed (${result.status})`)
}
const node = (file, argv = [], cwd = root) => run(process.execPath, [file, ...argv], cwd)
const pnpm = (argv, cwd) => process.platform === 'win32'
  ? run('cmd.exe', ['/d', '/c', 'pnpm', ...argv], cwd, [0], pnpmEnvironment())
  : run('pnpm', argv, cwd, [0], pnpmEnvironment())
function pnpmEnvironment() {
  return { ...process.env, PNPM_CONFIG_WORKSPACE_DIR: root }
}
async function exists(file) { try { await fs.access(file); return true } catch (error) { if (error.code !== 'ENOENT') throw error; return false } }
async function fingerprint(files) {
  const hash = createHash('sha256')
  for (const file of files) hash.update(file).update('\0').update(await fs.readFile(file)).update('\0')
  return hash.digest('hex')
}
// Explicit bundled plugins can inject private, environment-dependent build inputs.
// Their release pipeline verifies the versioned package before reusing it.
const runtimeInputs = () => payloadInputs(root)
const component = webOnly || bundledPlugins.length || bundle.agentDirectories.length
  ? null : buildReceipt(root, 'AI payload:' + output, runtimeInputs, [output], 'managed-v2:' + (targetPlatform ?? process.platform) + ':' + (process.env.HERON_AI_RUNTIME_VERSION ?? ''))
if (component?.reusable) process.exit(0)
await fs.mkdir(cache, { recursive: true })
const workspace = JSON.parse(await fs.readFile(path.join(root, 'package.json'), 'utf8'))
const sdkInputs = ['package.json', 'pnpm-lock.yaml', 'pnpm-workspace.yaml'].map(file => path.join(root, file))
const sdkHash = await fingerprint(sdkInputs)
const sdkStamp = path.join(cache, 'dependencies.source.json')
if (!(await exists(path.join(root, 'node_modules/.modules.yaml'))) || !(await exists(sdkStamp)) || await fs.readFile(sdkStamp, 'utf8') !== sdkHash) {
  pnpm(['install', '--frozen-lockfile'], root)
  await fs.writeFile(sdkStamp, sdkHash)
}

const { packDshWeb } = await import('./pack-dsh-web.mjs')

// Assemble in a fresh directory. Replace only product-owned files after validating the new graph.
const stage = await fs.mkdtemp(path.join(cache, 'managed-'))
const runtime = stage
const plugins = []
const webClients = []
const providerAssets = new Map()
let brand
async function json(file, value) {
  await fs.writeFile(file, JSON.stringify(value, null, 2) + '\n', { mode: 0o600 })
}
async function pluginDirectory(name) {
  if (!/^[a-z0-9][a-z0-9._-]*$/.test(name) || plugins.some(p => p.name === name))
    throw Error('Invalid or duplicate plugin: ' + name)
  const folder = path.join(runtime, 'plugins', name)
  await fs.mkdir(folder, { recursive: true })
  return folder
}
async function packAgent(directory) {
  const { manifest, mcp } = readAgentBundle(directory)
  const target = await pluginDirectory(manifest.name)
  const selection = bundle.selections.get(directory)
  await fs.cp(directory, target, { recursive: true, filter: file => {
    const stat = lstatSync(file)
    if (stat.isSymbolicLink()) throw Error('Agent Plugin contains a link: ' + file)
    const relative = path.relative(directory, file)
    // Keep editable sources alongside the PNGs used by plugin and skill manifests.
    const asset = relative.replaceAll('\\', '/')
    if ((asset === 'assets/logo.svg' && manifest.extensions?.['io.heron-ai']?.icon === './assets/logo.png' ||
         /^skills\/[^/]+\/assets\/icon\.svg$/.test(asset)) && existsSync(file.slice(0, -4) + '.png')) return false
    return !['plugin.json', 'mcp.json'].includes(relative) &&
      bundleFileIncluded({}, relative, stat.isDirectory()) && selectedFile(manifest, selection, relative)
  } })
  await json(path.join(target, 'agent-plugin.json'), selectedAgentManifest(manifest, selection))
  if (mcp) await json(path.join(target, 'mcp.json'), selectedMcpServers(mcp, selection))
  dropExcludedLinks(target, selection)
  plugins.push({ name: manifest.name, version: manifest.version, kind: 'agent' })
}
async function packContent(directory) {
  const manifest = JSON.parse(await fs.readFile(path.join(directory, 'package.json'), 'utf8'))
  const selection = bundle.selections.get(directory)
  const { content = {}, managed = {}, skills } = manifest.heronAI
  if (!Object.keys(content).length && !skills && !managed.entrypoints?.length)
    throw Error('No managed plugin contributions for ' + manifest.name)
  // Only explicitly bundled, trusted packages can register UI code. Never
  // expose an installed agent's files, Node entry point or MCP configuration.
  for (const relative of managed.web ?? []) {
    if (!/^[a-z0-9][a-z0-9-]*$/.test(relative)) throw Error('Invalid browser plugin directory')
    const client = path.join(directory, relative)
    if (['', 'package.json', 'client.js'].some(file => lstatSync(path.join(client, file)).isSymbolicLink() ||
        !selectedFile(manifest, selection, path.join(relative, file))))
      throw Error('Invalid browser plugin inputs: ' + relative)
    webClients.push({ directory: client, include: file => selectedFile(manifest, selection, path.join(relative, file)) })
  }
  for (const [id, source] of Object.entries(managed.providerIcons ?? {})) {
    if (!/^[a-z0-9][a-z0-9-]*$/.test(id) || providerAssets.has(id) || !/\.(png|ico|svg)$/i.test(source) ||
        !selectedFile(manifest, selection, source)) throw Error('Invalid provider icon: ' + id)
    const file = await fs.realpath(path.resolve(directory, source))
    if (!within(await fs.realpath(directory), file)) throw Error('Invalid provider icon path')
    providerAssets.set(id, file)
  }
  if (managed.brand) {
    const { label, logo } = managed.brand
    if (brand || typeof label !== 'string' || !label.trim() || label.length > 80 ||
        !/\.png$/i.test(logo) || !selectedFile(manifest, selection, logo))
      throw Error('Invalid or duplicate Web brand: ' + manifest.name)
    const image = await fs.realpath(path.resolve(directory, logo))
    if (!within(await fs.realpath(directory), image)) throw Error('Invalid Web logo')
    brand = { label, image, title: '' }
  }
  if (webOnly) return
  const target = await pluginDirectory(manifest.name)
  const entrypoints = managed.entrypoints ?? []
  if (entrypoints.some(id => id !== 'automation' || plugins.some(p => p.entrypoints?.includes(id))))
    throw Error('Unsupported or duplicate managed entry point in ' + manifest.name)
  for (const [key, relative] of Object.entries(content)) {
    if (!['provider-catalog.json','mcp-config.json','product.json'].includes(key))
      throw Error('Unknown plugin content: ' + key)
    const input = await fs.realpath(path.resolve(directory, relative))
    if (!within(await fs.realpath(directory), input) || !selectedFile(manifest, selection, relative))
      throw Error('Invalid plugin input: ' + relative)
    let data = JSON.parse(await fs.readFile(input, 'utf8'))
    if (key === 'mcp-config.json') {
      data = selectedMcpServers(data, selection)
      for (const server of Object.values(data.mcpServers ?? {})) {
        if (!server.bearerTokenEnv) continue
        const token = mcpBuildInputs.tokens.get(server.bearerTokenEnv)
        if (!token) throw Error('Missing MCP build credential')
        server.bearerToken = token
        delete server.bearerTokenEnv
      }
    }
    await json(path.join(target, key === 'mcp-config.json' ? 'mcp.json' : key), data)
  }
  for (const relative of [skills, ...(managed.assets ?? [])].filter(Boolean)) {
    const from = path.resolve(directory, relative)
    if (from === directory || !within(directory, from)) throw Error('Plugin asset outside bundle')
    const destination = relative === skills ? 'skills' : relative
    await fs.cp(from, path.join(target, destination), { recursive: true, filter: file => {
      if (lstatSync(file).isSymbolicLink()) throw Error('Linked plugin asset')
      const local = path.relative(directory, file)
      return bundleFileIncluded(manifest, local, lstatSync(file).isDirectory()) && selectedFile(manifest, selection, local)
    } })
  }
  dropExcludedLinks(target, selection)
  plugins.push({ name: manifest.name, version: manifest.version, kind: 'content', entrypoints })
}
async function packWeb() {
  const www = path.join(runtime, 'wwwroot')
  const profile = brand ?? { label: 'Heron', image: path.join(web, 'assets/runtime-logo.png'), title: 'Heron' }
  await fs.mkdir(www, { recursive: true })
  await fs.copyFile(profile.image, path.join(www, 'heron.png'))
  const icons = {}
  const logos = path.join(web, 'assets/model-logos')
  for (const file of (await fs.readdir(logos)).sort()) {
    if (!/^[a-z0-9-]+\.(?:svg|ico)$/.test(file)) continue
    const id = path.basename(file, path.extname(file))
    if (!providerAssets.has(id)) providerAssets.set(id, path.join(logos, file))
  }
  for (const [id, file] of providerAssets) {
    const name = 'provider-' + id + path.extname(file)
    // Keep SVGs as image data. Don't publish a configurable SVG as a same-origin document.
    const monochrome = /\.svg$/i.test(file)
    const src = monochrome ? 'data:image/svg+xml;base64,' + (await fs.readFile(file)).toString('base64') : './' + name
    if (!monochrome) await fs.copyFile(file, path.join(www, name))
    icons[id] = { src, monochrome, scale: 1 }
  }
  await packDshWeb(www, webClients, { enabled: true, label: profile.label, logo: './heron.png',
    monochrome: false, title: profile.title, subtitle: '', heroMarkSize: 84, tokens: null, language: null }, icons)
  await fs.appendFile(path.join(www, 'assets/licenses.txt'), '\n\nModel logos / LICENSE.lobe-icons\n' + await fs.readFile(path.join(logos, 'LICENSE.lobe-icons'), 'utf8'))
  await fs.copyFile(path.join(root, 'packages/dsh-web/LICENSE'), path.join(www, 'DSH-LICENSE.txt'))
}
async function mirror(source, destination) {
  await fs.mkdir(destination, {recursive: true})
  if (process.platform === 'win32') run('robocopy', [source, destination, '/MIR', '/XJ', '/NC', '/NS', '/R:2', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP'],
    root, [0,1,2,3,4,5,6,7])
  else {
    await fs.rm(destination, { recursive: true })
    await fs.cp(source, destination, { recursive: true })
  }
}
async function packHost() {
  const runtimeTitle = brand?.label ?? 'HeronAI'
  if (!/^[\p{L}\p{N} ._-]+$/u.test(runtimeTitle)) throw Error('Invalid runtime product name')
  const hostArgs = (targetPlatform ?? process.platform) === 'win32'
    ? ['--runtime', 'win-x64', '--self-contained', 'true', '-p:UseAppHost=true', '-p:RuntimeProductName=' + runtimeTitle] : []
  if (hostArgs.length && process.env.HERON_AI_RUNTIME_VERSION)
    hostArgs.push('-p:RuntimeFrameworkVersion=' + process.env.HERON_AI_RUNTIME_VERSION)
  run('dotnet', ['publish', 'Runtime/Heron.AI.csproj', '-c', 'Release', ...hostArgs,
    '--nologo', '-o', runtime])
  if ((targetPlatform ?? process.platform) === 'win32')
    await fs.rename(path.join(runtime, 'Heron.AI.MAF.exe'), path.join(runtime, 'HeronAI.exe'))
  await packWeb()
  for (const file of ['LICENSE', 'THIRD-PARTY-NOTICES.md'])
    await fs.copyFile(path.join(root, file), path.join(stage, file))
  await json(path.join(stage, 'package.json'), { name: workspace.name, version: workspace.version })
  await fs.copyFile(path.join(root, 'Runtime/Providers/provider-catalog.json'), path.join(runtime, 'provider-catalog.json'))
  for (const directory of new Set([...builtInAgentPlugins, ...bundle.agentDirectories])) await packAgent(directory)
  await json(path.join(runtime, 'plugins.json'), { version: 1, plugins })
  if (!bundledPlugins.length && !bundle.agentDirectories.length) assertPublicPayload(stage)
  const verify = folder => node(path.join(root, 'scripts/verify-payload.mjs'), [folder, targetPlatform ?? process.platform])
  verify(stage)
  await fs.mkdir(output, { recursive: true })
  if (await exists(host)) {
    if ((await fs.lstat(host)).isSymbolicLink() || !(await exists(path.join(host, 'main.mjs')) ||
        await exists(path.join(host, 'Heron.AI.MAF.dll')) || await exists(path.join(host, 'maf/Heron.AI.MAF.dll')) || !(await fs.readdir(host)).length))
      throw Error('Not a product-owned AIHost directory')
  }
  const oldNode = path.join(output, 'node')
  if (await exists(oldNode)) {
    if ((await fs.lstat(oldNode)).isSymbolicLink() || (await fs.readdir(oldNode)).some(f => !['node.exe', 'node', 'LICENSE'].includes(f)) ||
        !(await exists(path.join(host, 'main.mjs')))) throw Error('Unexpected Node directory in build output')
    await fs.rm(oldNode, { recursive: true })
  }
  await mirror(stage, host)
  verify(output)
}
try {
  for (const directory of bundledPlugins) await packContent(directory)
  if (webOnly) {
    const target = path.join(output, 'wwwroot')
    if (await exists(target) && ((await fs.lstat(target)).isSymbolicLink() ||
        (await fs.readdir(target)).length && !(await exists(path.join(target, 'dsh-boot.js')))))
      throw Error('Not a DSH Web output directory')
    await packWeb()
    await mirror(path.join(stage, 'wwwroot'), target)
  } else await packHost()
} finally {
  await fs.rm(stage, { recursive: true, force: true })
}
component?.commit()
console.log((webOnly ? 'DSH Web ready: ' : 'Heron.AI product ready: ') + output)
