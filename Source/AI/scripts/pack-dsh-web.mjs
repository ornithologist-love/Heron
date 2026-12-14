// Assemble the DSH browser surface at build time. Only Web factories, their static
// assets and the Web shell are served by the managed host.
import fs from 'node:fs/promises'
import path from 'node:path'
import { bootInjections, orderByModuleGraph } from '../packages/dsh-web/graph.mjs'
import { buildWebShell, writeNotices } from './build-web-shell.mjs'
import { buildBridge, buildClients } from './build-web-clients.mjs'
import { createHash } from 'node:crypto'

const bridge = 'heron-maf-bridge'
const modules = '@deepseek-ai/dsh-client-modules'
const gateway = '@deepseek-ai/dsh-api-gateway'
const replaced = new Set([gateway, '@deepseek-ai/dsh-client-connection', '@deepseek-ai/dsh-client-file-upload'])
const read = async file => JSON.parse(await fs.readFile(file, 'utf8'))
const revision = text => createHash('sha256').update(text).digest('hex').slice(0, 16)
const browserScript = async file => (await fs.readFile(file, 'utf8')).replace(/(?:\r?\n)?\/\/# sourceMappingURL=[^\r\n]*\s*$/, '\n')

// The upstream module system uses the single-resource combo spelling when
// computing a lazy chunk URL. Map that spelling to the static entry on retry.
function staticBundle(url) {
  return new Promise((resolve, reject) => {
    const script = document.createElement('script')
    script.src = url.replace(/^plugins\/\?\?([^?&,]+\/client\.js)&rev=/, 'plugins/$1?rev=')
    script.onload = () => { script.remove(); resolve() }
    script.onerror = () => { script.remove(); reject(Error('Failed to load ' + url)) }
    document.head.append(script)
  })
}

export async function packDshWeb(www, webClients, profile, icons) {
  const inputs = await buildWebShell(www)
  const bridgeScript = await buildBridge(inputs)
  await fs.writeFile(path.join(www, 'heron-bridge.js'), bridgeScript, { flag: 'wx' })
  const rows = new Map()
  async function add(id, body, { inject = [], external = [], immediately = false } = {}) {
    if (!/^(?:@[a-z0-9-]+\/)?[a-z0-9-]+$/.test(id) || rows.has(id) || !body.includes('__ModuleLoader__.load('))
      throw Error('Invalid Web factory: ' + id)
    const folder = path.join(www, 'plugins', id)
    await fs.mkdir(folder, { recursive: true })
    await fs.writeFile(path.join(folder, 'client.js'), body)
    const rev = revision(body)
    rows.set(id, { id, url: 'plugins/??' + id + '/client.js&rev=' + rev, rev, immediately, external,
      inject: [...new Set(inject.map(dep => replaced.has(dep) ? bridge : dep))] })
    return folder
  }
  await add(bridge, 'window.__ModuleLoader__.load({id:"heron-maf-bridge",factory:()=>window.HeronBridge})\n',
    { inject: ['@deepseek-ai/dsh-typert-registry'], immediately: true })
  // Five upstream client controllers import pure stream utilities through
  // gateway/client. Keep this module identity without mounting another service.
  await add(gateway, 'window.__ModuleLoader__.load({id:' + JSON.stringify(gateway) + ',factory:()=>{\n' +
    'const {RemoteJournalStream,RemoteSnapshotStream,RemoteStreamCarrierError,isRemoteFailure}=window.HeronBridge\n' +
    'return {RemoteJournalStream,RemoteSnapshotStream,RemoteStreamCarrierError,isRemoteFailure,apply(){}}\n}})\n',
    { inject: [bridge] })

  await buildClients(add, inputs)
  // The managed payload and its build receipt must never depend on the old host or offline tools.
  for (const name of Object.keys(inputs)) {
    if (/^(?:(?:upstream|tools|connectors|tests)\/|packages\/(?!dsh-web\/))/.test(name.replaceAll('\\', '/')))
      throw Error('Unexpected Web dependency: ' + name)
  }
  await writeNotices(www, inputs)
  const heads = []
  for (const { directory: dir, include } of webClients) {
    const manifest = await read(path.join(dir, 'package.json'))
    const client = manifest.dsh?.client
    if (client?.platform !== 'web' || manifest.exports?.['./client'] !== './client.js')
      throw Error('Expected a DSH Web client: ' + dir)
    const body = await browserScript(path.join(dir, 'client.js'))
    if (!body.includes("id: '" + manifest.name + "'") && !body.includes('id: "' + manifest.name + '"'))
      throw Error('Client factory ID does not match ' + manifest.name)
    const folder = await add(manifest.name, body, client)
    if (client.head) {
      if (client.head !== './head.js' || !include('head.js') || !(await fs.lstat(path.join(dir, 'head.js'))).isFile())
        throw Error('Invalid Web head: ' + manifest.name)
      await fs.copyFile(path.join(dir, 'head.js'), path.join(folder, 'head.js'))
      heads.push('<script src="./plugins/' + manifest.name + '/head.js"></script>')
    }
    const assets = path.join(dir, 'assets')
    const directory = await fs.lstat(assets).catch(e => { if (e.code !== 'ENOENT') throw e })
    if (directory) {
      if (!directory.isDirectory()) throw Error('Invalid Web assets: ' + manifest.name)
      for (const file of await fs.readdir(assets, { withFileTypes: true })) {
        if (!include(path.join('assets', file.name))) continue
        if (!file.isFile() || !/\.(?:png|ico|webp|jpe?g|svg|json|css)$/i.test(file.name))
          throw Error('Unsupported Web asset: ' + file.name)
        await fs.mkdir(path.join(folder, 'assets'), { recursive: true })
        await fs.copyFile(path.join(assets, file.name), path.join(folder, 'assets', file.name))
      }
    }
  }
  const entries = orderByModuleGraph([...rows.values()])
  const batches = entries.map(({ id, rev }) => ({
    phase: id === modules ? 'bootstrap' : 'application',
    url: 'plugins/' + id + '/client.js?rev=' + rev, rev, entries: [id],
  }))
  const graph = { rev: revision(JSON.stringify(entries) + bridgeScript), entries, batches }
  const tags = []
  const preset = { namespace: 'common-brand', profile }
  await fs.writeFile(path.join(www, 'dsh-brand.js'),
    'window.__HERON_PROVIDER_ICONS__ = ' + JSON.stringify(icons) + ';\n' +
    'window.__DSH_BRAND__ = ' + JSON.stringify(preset) + ';\n' +
    'window.__DSH_CONVERSATION_OPTIONS__ = { showHeroText: false, unboundWorkspaceLabel: "临时会话" };\n' +
    'window.__DSH_LAYOUT_OPTIONS__ = { documentTitle: window.__DSH_BRAND__.profile.label };\n')
  tags.push('<script src="./dsh-brand.js"></script>', ...heads)
  // The Web manifest describes the actual product PNG, which varies by edition.
  const logo = await fs.readFile(path.join(www, 'heron.png'))
  if (logo.length < 24 || logo.toString('hex', 0, 8) !== '89504e470d0a1a0a' || logo.toString('ascii', 12, 16) !== 'IHDR')
    throw Error('Expected a PNG for the product icon')
  const sizes = logo.readUInt32BE(16) + 'x' + logo.readUInt32BE(20)
  const manifest = path.join(www, 'manifest.webmanifest')
  await fs.writeFile(manifest, JSON.stringify({ ...await read(manifest), name: profile.label, short_name: profile.label,
    icons: [{ src: profile.logo, sizes, type: 'image/png' }] }))
  // External scripts preserve the upstream injection order under script-src 'self'.
  for (const item of bootInjections(graph)) {
    if (item.kind === 'script') {
      await fs.writeFile(path.join(www, 'dsh-loader.js'),
        // Zod supports interpreted validation. Skip its dynamic-code probe.
        '(globalThis.__zod_globalConfig ??= {}).jitless = true;\n' + item.text + '\n;' +
        '(window.__DSH_TRANSPORT__ ??= {}).loadBundle = ' + staticBundle.toString() + '\n')
      tags.push('<script src="./dsh-loader.js"></script>')
    } else if (item.kind === 'script-preload') tags.push('<link rel="preload" as="script" href="./' + item.src + '">')
    else if (item.kind === 'script-src') tags.push('<script src="./' + item.src + '"></script>')
    else if (item.kind === 'global' && item.name === '__DSH_BOOT__') {
      await fs.writeFile(path.join(www, 'dsh-boot.js'), 'window.__DSH_BOOT__ = ' + JSON.stringify(item.value) + '\n')
      tags.push('<script src="./dsh-boot.js"></script>', '<script src="./heron-bridge.js"></script>')
    } else throw Error('Unsupported Web boot injection: ' + item.kind)
  }
  const index = path.join(www, 'index.html')
  const html = await fs.readFile(index, 'utf8')
  await fs.writeFile(index, html.replace('<script type="module"', tags.join('\n    ') + '\n    <script type="module"'))
  console.log('[dsh-web] Packed ' + entries.length + ' managed browser modules')
}
