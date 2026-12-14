import { isBuiltin } from 'node:module'
import { dirname, resolve } from 'node:path'
import { CREPE_THEME_ENTRY, bundleCrepeTheme, crepeThemeModule } from './crepe-theme.ts'
import { clientBundle } from '../../dsh/packages/client/tsdown.client.ts'

const configure = clientBundle(import.meta.dirname, ['lib/types/index.js'])

/** Virtual id of the bundled Crepe theme module, and its generated source per build. */
const CREPE_THEME_ID = '\0markdown-editor-crepe-theme'
const modules = new Map<string, string>()

const crepeThemePlugin = {
  name: 'markdown-editor-crepe-theme',
  enforce: 'pre' as const,
  buildStart() { modules.clear() },
  async resolveId(source: string, importer: string | undefined) {
    if (source !== CREPE_THEME_ENTRY || importer === undefined) return null
    const { css } = await bundleCrepeTheme(importer)
    // Rolldown reads a virtual module through `load`, not the `code` a
    // `resolveId` result carries, so the text waits there under its id.
    modules.set(CREPE_THEME_ID, crepeThemeModule(css))
    return { id: CREPE_THEME_ID, sideEffects: true }
  },
  load(id: string) {
    return modules.get(id) ?? null
  },
}

const browserDepsPlugin = {
  name: 'markdown-editor-browser-dependencies',
  resolveId(source: string, importer?: string) {
    // vfile's package imports otherwise resolve to the Node face in this CJS build.
    if (!importer || !/[\\/]vfile[\\/]lib[\\/]index\.js$/.test(importer)) return null
    if (source === '#minpath' || source === '#minproc' || source === '#minurl') {
      return resolve(dirname(importer), `${source.slice(1)}.browser.js`)
    }
    return null
  },
  generateBundle(_options: unknown, output: Record<string, { type: string; imports?: string[]; dynamicImports?: string[] }>) {
    for (const item of Object.values(output)) {
      if (item.type !== 'chunk') continue
      const builtin = [...(item.imports ?? []), ...(item.dynamicImports ?? [])].find(isBuiltin)
      if (builtin) throw new Error(`Markdown browser bundle imports ${builtin}`)
    }
  },
}

export default () => configure({ env: { DSH_BUILD_FACE: 'client' } }).flatMap((config) => {
  if (config.platform !== 'browser') return [config]
  const core = {
    ...config,
    plugins: [crepeThemePlugin, config.plugins, browserDepsPlugin],
  }
  const crepeChunk = {
    ...core,
    entry: { 'client-crepe': 'lib/types/client/crepe-chunk.js' },
    clean: false,
    outputOptions: {
      ...(typeof core.outputOptions === 'object' ? core.outputOptions : {}),
      entryFileNames: 'client-crepe.js',
      banner: 'globalThis.__heronAiMarkdownCrepe__ = (require) => {',
      footer: 'return module.exports; };',
      intro: 'var module = { exports: {} }; var exports = module.exports;',
      codeSplitting: false,
    },
  }
  return [core, crepeChunk]
})
