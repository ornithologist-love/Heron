// The desktop and CLI both launch the same .NET application.
import fs from 'node:fs'
import path from 'node:path'
const root = path.resolve(process.argv[2])
const host = fs.existsSync(path.join(root, 'AiHost')) ? path.join(root, 'AiHost') : root
const runtime = path.join(host, 'maf')
if (host !== root && fs.existsSync(path.join(root, 'node'))) throw Error('Unexpected Node runtime')
for (const name of ['main.mjs', 'dsh', 'heron-ai', 'node_modules'])
  if (fs.existsSync(path.join(host, name))) throw Error('Legacy runtime in payload: ' + name)
function requireFile(name) {
  const file = path.join(host, name)
  if (!fs.lstatSync(file).isFile() || !fs.statSync(file).size) throw Error('Missing payload input: ' + name)
  return file
}
for (const file of ['LICENSE', 'THIRD-PARTY-NOTICES.md', 'package.json', 'maf/wwwroot/index.html', 'maf/wwwroot/heron.png',
  'maf/wwwroot/DSH-LICENSE.txt', 'maf/wwwroot/assets/licenses.txt', 'maf/Heron.AI.MAF.dll', 'maf/Heron.AI.MAF.runtimeconfig.json', 'maf/Heron.AI.MAF.deps.json',
  'maf/Heron.Pregel.dll', 'maf/Microsoft.Agents.AI.Harness.dll', 'maf/provider-catalog.json'])
  requireFile(file)
if ((process.argv[3] ?? process.platform) === 'win32')
  for (const asset of ['HeronAI.exe', 'hostfxr.dll', 'coreclr.dll', 'hostpolicy.dll', 'Microsoft.AspNetCore.dll'])
    requireFile('maf/' + asset)
const html = fs.readFileSync(path.join(runtime, 'wwwroot/index.html'), 'utf8')
const webFile = name => requireFile('maf/wwwroot/' + name)
for (const [, asset] of html.matchAll(/(?:src|href)="\.\/([^"?#]+)/g)) webFile(asset)
for (const name of ['dsh-loader.js', 'dsh-brand.js', 'dsh-boot.js', 'heron-bridge.js'])
  if (!html.includes('src="./' + name + '"')) throw Error('Missing browser bootstrap: ' + name)
if (!html.includes('rel="stylesheet"') || !html.includes('type="module"')) throw Error('Missing Web shell assets')
const graph = JSON.parse(fs.readFileSync(webFile('dsh-boot.js'), 'utf8').replace(/^window\.__DSH_BOOT__ = /, ''))
const ids = new Set(graph.entries.map(row => row.id))
if (ids.size !== graph.entries.length || !ids.has('heron-maf-bridge') ||
    !ids.has('heron-brand') || ids.has('@deepseek-ai/dsh-client-ui-brand-official') ||
    ids.has('@deepseek-ai/dsh-client-connection') || ids.has('@deepseek-ai/dsh-client-file-upload'))
  throw Error('Unexpected browser transport or duplicate Web factory')
for (const feature of ['client-modules', 'api-session-controller', 'api-workspace-controller',
  'client-ui-renderer', 'client-ui-layout', 'client-ui-session', 'client-ui-chat', 'client-ui-sidebar'])
  if (!ids.has('@deepseek-ai/dsh-' + feature)) throw Error('Missing Web module: ' + feature)
for (const row of graph.entries) {
  if (!/^(?:@[a-z0-9-]+\/)?[a-z0-9-]+$/.test(row.id)) throw Error('Invalid Web module name')
  const file = 'plugins/' + row.id + '/client.js'
  const body = fs.readFileSync(webFile(file), 'utf8')
  if (!body.includes('__ModuleLoader__.load(') || !graph.batches.some(batch =>
    batch.url === file + '?rev=' + row.rev && batch.entries.includes(row.id)))
    throw Error('Invalid browser module: ' + row.id)
  for (const [, chunk] of body.matchAll(/require\.async\(["'`](?:\.\/)?(client\.[a-zA-Z0-9._-]+\.js)["'`]\)/g))
    webFile('plugins/' + row.id + '/' + chunk)
}
const document = JSON.parse(fs.readFileSync(requireFile('maf/plugins.json')))
const names = new Set()
if (document.version !== 1 || !Array.isArray(document.plugins)) throw Error('Invalid plugin collection')
for (const plugin of document.plugins) {
  if (!/^[a-z0-9][a-z0-9._-]*$/.test(plugin.name) || names.has(plugin.name)) throw Error('Invalid or duplicate plugin')
  names.add(plugin.name)
  const directory = path.join(runtime, 'plugins', plugin.name)
  if (!fs.lstatSync(directory).isDirectory()) throw Error('Missing plugin directory')
  if (plugin.kind === 'agent') {
    const data = JSON.parse(fs.readFileSync(requireFile('maf/plugins/' + plugin.name + '/agent-plugin.json')))
    if (data.name !== plugin.name) throw Error('Agent Plugin identity mismatch')
  } else if (plugin.kind !== 'content') throw Error('Unknown managed plugin kind')
}
function inspect(dir) {
  for (const entry of fs.readdirSync(dir,{withFileTypes:true})) {
    if (entry.isSymbolicLink() || ['node.exe','node','node_modules','plugin.json'].includes(entry.name)) throw Error('Unexpected runtime file: ' + entry.name)
    if (entry.isDirectory()) inspect(path.join(dir,entry.name))
  }
}
inspect(host)
console.log('[ai-payload] Verified managed runtime, Web assets and ' + names.size + ' plugins')
