import { readFile } from 'node:fs/promises'
import { XMLParser } from 'fast-xml-parser'

export const themeFile = new URL('../../ClientControls/Controls/Themes/ColorTokens.axaml', import.meta.url)

// Only ship the brushes referenced by the WebUI. Resolve each variant independently.
export async function heronThemeCss(css) {
  const parser = new XMLParser({ ignoreAttributes: false, parseTagValue: false })
  const root = parser.parse(await readFile(themeFile, 'utf8')).ResourceDictionary
  const variants = root['ResourceDictionary.ThemeDictionaries'].ResourceDictionary
  const keys = new Set([...css.matchAll(/var\(--heron-([\w]+)\)/g)].map(match => match[1]))
  function rules(mode, selector) {
    const variant = variants.find(row => row['@_x:Key'] === mode)
    const colors = new Map(variant.Color.map(row => [row['@_x:Key'], row['#text']]))
    const brushes = new Map(variant.SolidColorBrush.map(row => [row['@_x:Key'], row]))
    const lines = []
    for (const key of keys) {
      const brush = brushes.get(key)
      const raw = brush?.['#text'] ?? brush?.['@_Color']
      const reference = raw?.match(/^\{StaticResource (\w+)\}$/)
      const color = reference ? colors.get(reference[1]) : raw
      if (!/^#[\da-f]{6}([\da-f]{2})?$/i.test(color))
        throw Error('Missing or unsupported Heron brush: ' + mode + '/' + key)
      // Avalonia uses #AARRGGBB, CSS uses #RRGGBBAA.
      const value = color.length === 9 ? '#' + color.slice(3) + color.slice(1, 3) : color
      lines.push('  --heron-' + key + ': ' + value + ';')
    }
    return selector + ' {\n' + lines.join('\n') + '\n}\n'
  }
  return rules('Light', 'body') + rules('Dark', 'body[data-ds-dark-theme]') + css
}
