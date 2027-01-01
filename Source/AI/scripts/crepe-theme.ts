import { readFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, isAbsolute, resolve } from 'node:path'
import { bundleAsync, transform } from 'lightningcss'

/**
 * The Crepe theme entry is an aggregator of relative `@import` statements.
 * The shared client preset inlines one stylesheet per import through
 * lightningcss `transform`, which keeps `@import` rules verbatim, so the
 * browser would request `/block-edit.css` and its siblings from the page and
 * the whole theme would be missing. Resolve the graph here, so the preset
 * inlines one stylesheet that already carries every rule.
 */
export const CREPE_THEME_ENTRY = '@milkdown/crepe/theme/common/style.css'

/**
 * Whether a bundled stylesheet is the KaTeX distribution sheet.
 * @param file - absolute path lightningcss resolved an `@import` to.
 * @returns true for the KaTeX sheet, whose font faces the shell already publishes.
 */
function isKatexStylesheet(file: string): boolean {
  return file.replaceAll('\\', '/').includes('/katex/dist/katex.min.css')
}

/**
 * Read one stylesheet of the bundled theme graph.
 * The KaTeX sheet keeps its layout rules and loses its `@font-face`
 * declarations: the host shell already publishes every KaTeX face under
 * document-relative hashed URLs, while a bundled copy would carry the
 * distribution-relative `url(fonts/*.woff2)`, which resolves against the page
 * and 404s. Returning an empty rule list is what removes a rule; `null` and
 * `undefined` mean "unchanged".
 * @param file - absolute path of the stylesheet to read.
 * @returns the stylesheet text lightningcss should consume.
 */
function readThemeStylesheet(file: string): string {
  const source = readFileSync(file, 'utf8')
  if (!isKatexStylesheet(file)) return source
  return transform({
    filename: file,
    code: Buffer.from(source),
    minify: true,
    visitor: { Rule: { 'font-face': () => [] } },
  }).code.toString()
}

/**
 * Resolve the whole Crepe theme graph into one import-free stylesheet.
 * @param importer - module that imports the theme entry; its resolution roots apply.
 * @returns the bundled CSS text and the physical entry it came from.
 * @throws {Error} when the bundled graph still carries an unresolved `@import`.
 */
export async function bundleCrepeTheme(importer: string): Promise<{ css: string; entry: string }> {
  const entry = createRequire(importer).resolve(CREPE_THEME_ENTRY)
  const bundled = await bundleAsync({
    filename: entry,
    minify: true,
    resolver: {
      resolve(specifier: string, originatingFile: string) {
        if (specifier.startsWith('.') || isAbsolute(specifier)) {
          return resolve(dirname(originatingFile), specifier)
        }
        return createRequire(originatingFile).resolve(specifier)
      },
      read: readThemeStylesheet,
    },
  })
  const css = bundled.code.toString()
  if (css.includes('@import')) throw new Error(`Crepe theme bundle kept an unresolved @import: ${entry}`)
  return { css, entry }
}

/**
 * The module that stands in for the Crepe theme entry: the bundled text plus
 * the same `<style data-plugin-css>` injection the shared preset's plain-css
 * loader performs, so the source's side-effect import keeps working and the
 * tag stays idempotent across the core bundle and the lazy chunk.
 */
export function crepeThemeModule(css: string): string {
  const tagId = 'heron-ai-markdown-editor/crepe-theme.css'
  return [
    `const css = ${JSON.stringify(css)};`,
    `const tagId = ${JSON.stringify(tagId)};`,
    'if (typeof document !== \'undefined\' && document.querySelector(\'style[data-plugin-css=\' + JSON.stringify(tagId) + \']\') === null) {',
    '  const tag = document.createElement(\'style\');',
    '  tag.dataset.plugin = \'heron-ai-markdown-editor\';',
    '  tag.dataset.pluginCss = tagId;',
    '  tag.textContent = css;',
    '  document.head.appendChild(tag);',
    '}',
    'export default "";',
  ].join('\n')
}
