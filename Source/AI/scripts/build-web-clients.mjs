// The vendored clients use the shell's shared React/Cordis table. Everything
// else is built from local browser source or pinned third-party dependencies.
import { readFileSync } from 'node:fs'
import fs from 'node:fs/promises'
import path from 'node:path'
import { build } from 'esbuild'
import { heronThemeCss } from './heron-theme.mjs'
import { transform } from 'lightningcss'
import { bundleCrepeTheme, crepeThemeModule } from './crepe-theme.ts'
import { shellAliases } from './build-web-shell.mjs'
import { PLATFORM_MODULES } from '../packages/dsh-web/shell-src/web/platform.ts'
import modules from '../packages/dsh-web/clients.json' with { type: 'json' }
import paths from '../packages/dsh-web/aliases.json' with { type: 'json' }

const root = path.resolve(import.meta.dirname, '..')
const source = path.join(root, 'packages/dsh-web')
const clients = path.join(source, 'clients')
const alias = Object.fromEntries(Object.entries(paths).map(([name, file]) => [name, path.join(source, file)]))
for (const name of ['@deepseek-ai/schemastery', '@deepseek-ai/cosmokit']) alias[name] = shellAliases[name]

const base = {
  absWorkingDir: root, alias, target: 'es2022', platform: 'browser', bundle: true, write: false, metafile: true,
  legalComments: 'eof', minify: true, jsx: 'automatic', charset: 'utf8', logLimit: 5,
  define: { 'process.env.NODE_ENV': '"production"', 'process.env.DSH_CLIENT_VERSION': '"0.2.2-rc.5"',
    'process.env.DSH_CLIENT_TITLE': '"Heron.AI"', 'process.env.DSH_CLIENT_GIT_DIRTY': '"false"',
    'process.env.DSH_CLIENT_COMMIT_HASH': '"1f3cf8eb"' }
}

const lazy = ['markdown/frontmatter-fields', 'pdf/pdf', 'excel/excel']
function assets(inputs) {
  return {
    name: 'dsh-browser-assets',
    setup(builder) {
      builder.onResolve({ filter: /^@milkdown\/crepe\/theme\/common\/style\.css$/ }, args => ({
        path: args.importer, namespace: 'crepe-theme',
      }))
      builder.onLoad({ filter: /.*/, namespace: 'crepe-theme' }, async args => ({
        loader: 'js', contents: crepeThemeModule((await bundleCrepeTheme(args.path)).css),
      }))
      builder.onResolve({ filter: /mermaid-frame-asset\.generated\.ts$/ }, () => ({
        path: 'mermaid-frame', namespace: 'docking-frame',
      }))
      builder.onLoad({ filter: /.*/, namespace: 'docking-frame' }, async () => ({
        loader: 'ts', contents: (await import('./build-mermaid-frame-asset.mjs')).generated,
      }))
      // The original module loader requests these three heavy previews on demand.
      builder.onLoad({ filter: /[\\/](?:MarkdownBody|LazyPdfBody|LazyExcelBody)\.tsx$/ }, async args => ({
        loader: 'tsx',
        contents: (await fs.readFile(args.path, 'utf8')).replace(
          /import\('\.\/(frontmatter-fields|pdf|excel)\.tsx'\)/g, "require.async('./client.$1.js')")
      }))
      builder.onLoad({ filter: /[\\/]excel[\\/]worker\.ts$/ }, async args => {
        if (args.suffix !== '?raw') return
        const worker = await build({ ...base, entryPoints: [args.path], format: 'iife' })
        Object.assign(inputs, worker.metafile.inputs)
        return { loader: 'text', contents: worker.outputFiles[0].contents }
      })
      builder.onLoad({ filter: /\.(css|mjs)$/ }, async args => {
        if (args.suffix === '?inline' && path.basename(args.path) === 'design-platform.css')
          return { loader: 'text', contents: await heronThemeCss(await fs.readFile(args.path, 'utf8')) }
        if (['?inline', '?raw'].includes(args.suffix))
          return { loader: 'text', contents: await fs.readFile(args.path) }
        if (args.path.endsWith('.css') && !args.path.endsWith('.module.css')) {
          const css = transform({ filename: args.path, code: await fs.readFile(args.path), minify: true }).code.toString()
          return { loader: 'js', contents: 'const style = document.createElement("style");style.textContent=' +
            JSON.stringify(css) + ';document.head.append(style)' }
        }
        if (!args.path.endsWith('.module.css')) return
        const filename = path.relative(source, args.path).replaceAll('\\', '/')
        const result = transform({ filename, code: await fs.readFile(args.path),
          minify: true, cssModules: { pattern: '[hash]_[local]' } })
        // Native CSS module exports have no stable iteration order. Keep chunk revisions reproducible.
        const names = Object.fromEntries(Object.keys(result.exports).sort().map(key => [key, result.exports[key].name]))
        const css = result.code.toString().replace(/url\(\s*["']?(\.\.?\/[^)"']+\.png)["']?\s*\)/g,
          (_, relative) => 'url(data:image/png;base64,' + readFileSync(path.resolve(path.dirname(args.path), relative)).toString('base64') + ')')
        return { loader: 'js', contents: [
          'const element = document.createElement("style")',
          'element.textContent = ' + JSON.stringify(css),
          'document.head.append(element)',
          'export default ' + JSON.stringify(names),
        ].join('\n') }
      })
    }
  }
}

async function factory(row, entry, inputs, chunk) {
  const descriptor = { id: row.id, chunk }
  const result = await build({
    ...base, entryPoints: [entry], format: 'cjs', external: [...PLATFORM_MODULES, ...row.external ?? []],
    loader: { '.svg': 'dataurl', '.webp': 'dataurl' }, plugins: [assets(inputs)],
    banner: { js: 'window.__ModuleLoader__.load({' + JSON.stringify(descriptor).slice(1,-1) +
      ',factory:require=>{var module={exports:{}};var exports=module.exports;' },
    footer: { js: 'return module.exports;}})' }
  })
  Object.assign(inputs, result.metafile.inputs)
  return result.outputFiles[0].text
}

export async function buildClients(add, inputs, rows = modules) {
  for (const row of rows) {
    const entry = path.resolve(clients, row.entry)
    if (!entry.startsWith(clients + path.sep) || (row.format && row.format !== 'factory'))
      throw Error('Invalid built-in Web entry: ' + row.id)
    const code = row.format === 'factory' ? await fs.readFile(entry, 'utf8') : await factory(row, entry, inputs)
    const folder = await add(row.id, code, row)
    if (!folder) continue
    if (row.id === 'dsh-better-sidebar') await buildDocking(path.dirname(entry), folder, inputs)
    if (row.id === 'heron-ai-markdown-editor') await buildMarkdown(path.dirname(entry), folder, inputs)
    if (row.id === '@deepseek-ai/dsh-client-ui-sidebar-documentpreview') {
      for (const name of lazy) {
        const chunk = 'client.' + path.basename(name) + '.js'
        const code = await factory(row, path.join(path.dirname(entry), name + '.tsx'), inputs, chunk)
        await fs.writeFile(path.join(folder, chunk), code)
      }
    }
  }
}

async function buildDocking(docking, folder, inputs) {
  await fs.copyFile(path.join(docking, '../LICENSE'), path.join(folder, 'LICENSE.txt'))
  for (const name of ['editor', 'mermaid', 'terminal']) {
    const result = await build({
      ...base, entryPoints: [path.join(docking, 'chunks', name + '.tsx')], format: 'cjs',
      external: [...PLATFORM_MODULES], plugins: [assets(inputs)], loader: { '.svg': 'dataurl', '.webp': 'dataurl' },
      banner: { js: '(globalThis.__dshChunks__ ??= {})[' + JSON.stringify(name) + '] = require => {var module={exports:{}};var exports=module.exports;' },
      footer: { js: 'return module.exports;}' },
    })
    Object.assign(inputs, result.metafile.inputs)
    await fs.writeFile(path.join(folder, name + '.js'), result.outputFiles[0].contents)
  }
}

async function buildMarkdown(editor, folder, inputs) {
  const crepe = await build({
    ...base, entryPoints: [path.join(editor, 'crepe-chunk.tsx')], format: 'cjs',
    external: [...PLATFORM_MODULES], plugins: [assets(inputs)],
    banner: { js: 'globalThis.__heronAIMarkdownCrepe__ = require => {var module={exports:{}};var exports=module.exports;' },
    footer: { js: 'return module.exports;}' }
  })
  Object.assign(inputs, crepe.metafile.inputs)
  await fs.writeFile(path.join(folder, 'crepe.js'), crepe.outputFiles[0].contents)
}

export async function buildBridge(inputs) {
  const result = await build({ ...base, entryPoints: ['packages/dsh-web/bridge/main.js'],
    format: 'iife', globalName: 'HeronBridge' })
  Object.assign(inputs, result.metafile.inputs)
  return result.outputFiles[0].text
}
