import upstreams from '../config/upstreams.json' with { type: 'json' }
// The Web app owns the singleton table for every client factory, including React and Cordis.
import { build } from 'esbuild'
import * as fs from 'node:fs/promises'
import path from 'node:path'
import { PLATFORM_MODULES } from '../packages/dsh-web/shell-src/web/platform.ts'

const root = path.resolve(import.meta.dirname, '..')
const vendor = path.join(root, 'packages/dsh-web')
const source = path.join(vendor, 'shell-src')

export const shellAliases = Object.freeze({
  ...Object.fromEntries(Object.entries({
    cordis: 'cordis',
    cosmokit: 'cosmokit',
    schemastery: 'schemastery',
    'cordis-plugin-loader': 'loader',
    'dsh-client-web': 'web',
    'dsh-client-store': 'store',
    'dsh-client-ui-primitives': 'ui-primitives',
    'dsh-client-ui-slots': 'ui-slots',
    'dsh-client-ui-dockkit': 'ui-dockkit',
    'dsh-util-code-language': 'code-language',
    'dsh-util-workspace-path': 'workspace-path'
  }).map(([name, dir]) => ['@deepseek-ai/' + name, path.join(source, dir, 'index.ts')])),
  '@deepseek-ai/dsh-client-ui-theme/brand-font.css': path.join(source, 'fonts/brand-font.css')
})

const styles = {
  name: 'dsh-shell-styles',
  setup(builder) {
    // DSH reads CSS modules as a dictionary. esbuild exposes the local classes as named exports.
    builder.onLoad({ filter: /\.tsx?$/ }, async ({ path: file }) => {
      if (!file.startsWith(source + path.sep)) return
      const text = await fs.readFile(file, 'utf8')
      if (!text.includes('.module.css')) return
      return {
        loader: file.endsWith('.tsx') ? 'tsx' : 'ts',
        contents: text.replace(/^import (\w+) from (['"][^'"]+\.module\.css['"])/gm, 'import * as $1 from $2')
      }
    })
    // The original browser shell ships only the WOFF2 faces.
    builder.onLoad({ filter: /[\\/]katex[\\/]dist[\\/]katex\.min\.css$/ }, async ({ path: file }) => ({
      loader: 'css',
      contents: (await fs.readFile(file, 'utf8')).replace(/,url\([^)]+\.(?:woff|ttf)\) format\("[^"]+"\)/g, '')
    }))
  }
}

// Retain notices for the sources actually linked, including transitive browser dependencies.
export async function writeNotices(www, inputs) {
  const packages = new Set()
  const notices = []
  for (const [name, row] of Object.entries(upstreams.sources)) {
    if (!row.directory.startsWith('packages/dsh-web/clients/')) continue
    const texts = await Promise.all([row.license, row.notice].filter(Boolean)
      .map(file => fs.readFile(path.join(root, file), 'utf8')))
    notices.push([name + '@' + row.version, texts.join('\n')])
  }
  for (const name of Object.keys(inputs)) {
    const match = name.replaceAll('\\', '/').match(/^(.*node_modules\/(?:@[^/]+\/)?[^/]+)\//)
    if (match) packages.add(path.resolve(root, match[1]))
  }
  for (const dir of [vendor, ...['cordis', 'cosmokit', 'loader', 'schemastery'].map(p => path.join(source, p))]) {
    notices.push([path.basename(dir), await fs.readFile(path.join(dir, 'LICENSE'), 'utf8')])
  }
  for (const dir of packages) {
    const files = await fs.readdir(dir)
    if (!files.includes('package.json')) continue
    const { name, version, license } = JSON.parse(await fs.readFile(path.join(dir, 'package.json'), 'utf8'))
    const texts = await Promise.all(files.filter(f => /^(?:licen[cs]e|notice)(?:\.(?:md|txt))?$/i.test(f))
      .map(file => fs.readFile(path.join(dir, file), 'utf8')))
    notices.push([name + '@' + version, texts.join('\n') || String(license ?? '')])
  }
  await fs.writeFile(path.join(www, 'assets/licenses.txt'),
    notices.sort(([a], [b]) => a.localeCompare(b)).map(([name, text]) => name + '\n' + text.trim() + '\n').join('\n'))
  await fs.copyFile(path.join(source, 'fonts/Montserrat-OFL.txt'), path.join(www, 'assets/fonts/Montserrat-OFL.txt'))
}

async function compileShell(www, write) {
  const { metafile } = await build({
    absWorkingDir: root, outdir: www, write, entryPoints: [path.join(source, 'main.ts')],
    platform: 'browser', target: 'es2022', format: 'esm', splitting: true, bundle: true,
    jsx: 'automatic', alias: shellAliases, define: { 'process.env.NODE_ENV': '"production"' },
    loader: { '.woff2': 'file' }, plugins: [styles], legalComments: 'eof',
    entryNames: 'assets/index-[hash]', chunkNames: 'assets/chunks/[name]-[hash]',
    assetNames: 'assets/fonts/[name]-[hash]', minify: true, metafile: true
  })
  const entry = Object.entries(metafile.outputs).find(([, item]) =>
    item.entryPoint && path.resolve(root, item.entryPoint) === path.join(source, 'main.ts'))
  if (!entry?.[1].cssBundle) throw Error('Missing DSH Web entry or styles')
  const url = file => './' + path.relative(www, path.resolve(root, file)).replaceAll('\\', '/')
  return { script: url(entry[0]), sheet: url(entry[1].cssBundle), inputs: metafile.inputs }
}

export async function buildWebShell(www) {
  www = path.resolve(www)
  await fs.cp(path.join(vendor, 'shell'), www, {
    recursive: true, filter: file => !/^favicon(-dark)?\.svg$/.test(path.basename(file)),
  })
  const { script, sheet, inputs } = await compileShell(www, true)
  const html = (await fs.readFile(path.join(source, 'index.html'), 'utf8'))
    .replace('./src/main.ts', script).replace('./src/main.css', sheet)
  await fs.writeFile(path.join(www, 'index.html'), html)
  return inputs
}

// Compare content-addressed shell assets on startup without altering the assembled app.
export async function shellMatches(www) {
  const { script, sheet } = await compileShell(path.resolve(www), false)
  const html = await fs.readFile(path.join(www, 'index.html'), 'utf8')
  return html.includes(script) && html.includes(sheet)
}

// Keep the document's one set of input listeners, even when the view library is replaced.
const inputModality = {
  name: 'dsh-shared-modality',
  setup(builder) {
    builder.onResolve({ filter: /^\.\/input-modality\.ts$/ }, () => ({
      path: '@deepseek-ai/dsh-client-ui-primitives', external: true,
    }))
  },
}

// Compile both view libraries together. The live page supplies React, its store, and the loader.
// Keep long local CSS class names so the development sheet cannot collide with minified boot names.
export async function buildSharedViews() {
  const result = await build({
    absWorkingDir: root, outdir: 'views', write: false,
    stdin: { resolveDir: source, contents: [
      "import 'katex/dist/katex.min.css'", "import './fonts/brand-font.css'", "import './web/base.css'",
      "export * as primitives from './ui-primitives/index.ts'",
      "export { DockSurface, DockLayout, FloatLayer } from './ui-dockkit/index.ts'",
    ].join('\n') },
    platform: 'browser', target: 'es2022', format: 'cjs', bundle: true,
    jsx: 'automatic', alias: shellAliases, define: { 'process.env.NODE_ENV': '"production"' },
    external: PLATFORM_MODULES.filter(name => !name.endsWith('-ui-primitives') && !name.endsWith('-ui-dockkit')),
    loader: { '.woff2': 'dataurl' }, plugins: [inputModality, styles], legalComments: 'eof',
    minifySyntax: true, minifyWhitespace: true,
    banner: { js: 'document.currentScript.views = { create(require) { const module = { exports: {} }, exports = module.exports;' },
    footer: { js: 'return module.exports; } };' },
  })
  const js = result.outputFiles.find(file => file.path.endsWith('.js')).text
  const css = result.outputFiles.find(file => file.path.endsWith('.css')).text
  return { 'client.js': js + '\ndocument.currentScript.views.styles = ' + JSON.stringify(css) + ';\n' }
}
