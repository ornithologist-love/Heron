import { watch } from 'node:fs'
import { lstat, readFile, readdir } from 'node:fs/promises'
import { createHash } from 'node:crypto'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { Script } from 'node:vm'
import { buildBridge, buildClient, readProductClient } from './build-web-clients.mjs'
import { buildSharedViews, shellMatches } from './build-web-shell.mjs'
import { themeFile } from './heron-theme.mjs'
import modules from '../packages/dsh-web/clients.json' with { type: 'json' }

const www = process.argv[2]
const web = path.resolve('packages/dsh-web')
// Only the module loader itself belongs to the bootstrap phase. "immediately" is a prefetch hint.
const bridge = { id: 'heron-maf-bridge' }
const clients = [bridge, ...modules.filter(row => row.id !== '@deepseek-ai/dsh-client-modules')]
const views = { id: '@heron-ai/shell-views' }
const dependencies = new Map()
const revisions = new Map()
const pending = new Set([...clients, views])
let timer, running = false
process.stdin.on('end', () => process.exit()).resume()

async function buildAdapter(inputs) {
  // Boot and the gateway retain the packaged global. Scope replacements to the live plugin's
  // factory, and use the original registration again if the source matches the signed script.
  const code = await buildBridge(inputs)
  if (code === await readFile(path.join(www, 'heron-bridge.js'), 'utf8'))
    return { 'client.js': await readFile(path.join(www, 'plugins', bridge.id, 'client.js'), 'utf8') }
  return { 'client.js': `window.__ModuleLoader__.load({id:"${bridge.id}",factory:()=>{\n${code}\nreturn HeronBridge\n}})\n` }
}

async function publish(row) {
  const Id = row.id
  // A directory notification can also arrive while the packaged shell is being checked.
  if (row === views && !revisions.has(Id) && await shellMatches(www)) return
  const inputs = {}
  const scripts = row === views ? await buildSharedViews()
    : row === bridge ? await buildAdapter(inputs)
    : row.product ? { 'client.js': await readProductClient(row.product, Id) } : await buildClient(row, inputs)
  if (!row.product && row !== views) {
    // Include imports from siblings and shared sources, also in lazy chunks and workers.
    const paths = Object.keys(inputs).map(name => name.replaceAll('\\', '/')).filter(name => name.startsWith('packages/dsh-web/'))
      .map(name => name.slice('packages/dsh-web/'.length).split('?')[0])
    dependencies.set(row, new Set(paths))
  }
  if (row.product || row.format === 'factory') {
    if (!scripts['client.js'].includes('__ModuleLoader__.load(')) throw Error('Missing module registration')
    new Script(scripts['client.js'], { filename: Id + '/client.js' })
  }
  const Files = {}
  const hash = createHash('sha256')
  let matchesPackage = row !== views && !revisions.has(Id)
  async function add(name, bytes) {
    hash.update(name).update('\0').update(bytes).update('\0')
    if (matchesPackage) matchesPackage = bytes.equals(await readFile(path.join(www, 'plugins', Id, name)))
    Files[name] = bytes
  }
  for (const [name, code] of Object.entries(scripts)) await add(name, Buffer.from(code))
  for (const name of row.assets ?? []) {
    const file = path.join(path.dirname(row.product), name)
    if (!(await lstat(file)).isFile()) throw Error('Invalid Web asset: ' + name)
    const data = await readFile(file)
    if (name.endsWith('.json')) JSON.parse(data.toString('utf8'))
    await add(name, data)
  }
  const Rev = 'hmr-' + hash.digest('hex').slice(0, 16)
  if (revisions.get(Id) === Rev) return
  revisions.set(Id, Rev)
  if (matchesPackage) return
  for (const name of Object.keys(Files)) Files[name] = Files[name].toString('base64')
  process.stdout.write(JSON.stringify({ Id, Rev, Files }) + '\n')
}

async function rebuild() {
  if (running) return
  running = true
  try {
    while (pending.size) {
      const [row] = pending
      pending.delete(row)
      try { await publish(row) }
      catch (error) {
        // A failed import may refer to a new file outside the old dependency graph.
        dependencies.delete(row)
        console.error('[HMR]', row.id, error.message)
      }
    }
  } finally { running = false }
}

function schedule(row) {
  pending.add(row)
  clearTimeout(timer)
  timer = setTimeout(rebuild, 150)
}

const theme = fileURLToPath(themeFile)
watch(path.dirname(theme), (_, file) => {
  if (file === path.basename(theme)) schedule(clients.find(row => row.id === '@deepseek-ai/dsh-client-ui-theme'))
})

for (const dir of ['clients', 'wire', 'shell-src', 'bridge', 'assets']) {
  watch(path.join(web, dir), { recursive: true }, (_, file) => {
    if (!file) return
    const relative = dir + '/' + file.split(path.sep).join('/')
    if (/^shell-src\/(?:(?:ui-primitives|ui-dockkit\/components|fonts)\/|web\/base\.css$)/.test(relative)) schedule(views)
    for (const row of clients) {
      const inputs = dependencies.get(row)
      if (!inputs || inputs.has(relative) || relative === 'clients/' + row.entry) schedule(row)
    }
  })
}

const product = process.argv[3]
if (product) {
  const manifest = async dir => JSON.parse(await readFile(path.join(dir, 'package.json'), 'utf8'))
  for (const name of (await manifest(product)).heronAI.managed.web) {
    const dir = path.join(product, name)
    const id = (await manifest(dir)).name
    if (!/^(?:@[a-z0-9-]+\/)?[a-z0-9-]+$/.test(id) || id === views.id || id === bridge.id) throw Error('Invalid Web client ID')
    // Only serve assets admitted by the product packager, never arbitrary files in the source tree.
    const assets = await readdir(path.join(www, 'plugins', id, 'assets'))
      .catch(error => { if (error.code === 'ENOENT') return []; throw error })
    const row = { id, product: path.join(dir, 'client.js'), assets: assets.sort().map(file => 'assets/' + file) }
    pending.add(row)
    watch(dir, { recursive: assets.length > 0 }, (_, file) => {
      if (!file || (file !== 'client.js' && !row.assets.includes(file.split(path.sep).join('/')))) return
      schedule(row)
    })
  }
}

// Rebuild the graph on startup. A restarted runtime must recover edits saved before its watcher
// existed, including when the desktop adapter was itself replaced. Publish only changed bundles.
await rebuild()
