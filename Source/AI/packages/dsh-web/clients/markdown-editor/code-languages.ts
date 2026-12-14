import { LanguageDescription, LanguageSupport, StreamLanguage } from '@codemirror/language'
import { cpp } from '@codemirror/lang-cpp'
import { css } from '@codemirror/lang-css'
import { go } from '@codemirror/lang-go'
import { html } from '@codemirror/lang-html'
import { java } from '@codemirror/lang-java'
import { javascript } from '@codemirror/lang-javascript'
import { json } from '@codemirror/lang-json'
import { markdown } from '@codemirror/lang-markdown'
import { python } from '@codemirror/lang-python'
import { rust } from '@codemirror/lang-rust'
import { sql } from '@codemirror/lang-sql'
import { xml } from '@codemirror/lang-xml'
import { yaml } from '@codemirror/lang-yaml'
import { csharp } from '@codemirror/legacy-modes/mode/clike'
import { cmake } from '@codemirror/legacy-modes/mode/cmake'
import { diff } from '@codemirror/legacy-modes/mode/diff'
import { dockerFile } from '@codemirror/legacy-modes/mode/dockerfile'
import { lua } from '@codemirror/legacy-modes/mode/lua'
import { powerShell } from '@codemirror/legacy-modes/mode/powershell'
import { shell } from '@codemirror/legacy-modes/mode/shell'
import { toml } from '@codemirror/legacy-modes/mode/toml'

function streamSupport(parser: Parameters<typeof StreamLanguage.define>[0]): LanguageSupport {
  return new LanguageSupport(StreamLanguage.define(parser))
}

/** Curated, synchronous CodeMirror languages for Crepe fenced code blocks.
 * Avoids pulling @codemirror/language-data (100+ dynamic chunks). */
export const CREPE_CODE_LANGUAGES: LanguageDescription[] = [
  LanguageDescription.of({ name: 'TypeScript', alias: ['ts', 'tsx', 'typescript'], support: javascript({ typescript: true, jsx: true }) }),
  LanguageDescription.of({ name: 'JavaScript', alias: ['js', 'jsx', 'mjs', 'cjs', 'javascript'], support: javascript({ jsx: true }) }),
  LanguageDescription.of({ name: 'JSON', alias: ['json', 'jsonc', 'jsonl'], support: json() }),
  LanguageDescription.of({ name: 'C#', alias: ['cs', 'csharp', 'c#', 'csx'], support: streamSupport(csharp) }),
  LanguageDescription.of({ name: 'C++', alias: ['c', 'h', 'cc', 'cpp', 'cxx', 'hpp', 'c++'], support: cpp() }),
  LanguageDescription.of({ name: 'PowerShell', alias: ['ps1', 'psm1', 'powershell', 'pwsh'], support: streamSupport(powerShell) }),
  LanguageDescription.of({ name: 'Shell', alias: ['sh', 'bash', 'zsh', 'shell'], support: streamSupport(shell) }),
  LanguageDescription.of({ name: 'Python', alias: ['py', 'python'], support: python() }),
  LanguageDescription.of({ name: 'Go', alias: ['go', 'golang'], support: go() }),
  LanguageDescription.of({ name: 'Rust', alias: ['rs', 'rust'], support: rust() }),
  LanguageDescription.of({ name: 'Java', alias: ['java'], support: java() }),
  LanguageDescription.of({ name: 'SQL', alias: ['sql'], support: sql() }),
  LanguageDescription.of({ name: 'HTML', alias: ['html', 'htm'], support: html() }),
  LanguageDescription.of({ name: 'XML', alias: ['xml', 'svg', 'axaml', 'xaml', 'csproj'], support: xml() }),
  LanguageDescription.of({ name: 'CSS', alias: ['css', 'scss', 'less'], support: css() }),
  LanguageDescription.of({ name: 'YAML', alias: ['yaml', 'yml'], support: yaml() }),
  LanguageDescription.of({ name: 'TOML', alias: ['toml'], support: streamSupport(toml) }),
  LanguageDescription.of({ name: 'Markdown', alias: ['md', 'markdown'], support: markdown() }),
  LanguageDescription.of({ name: 'Lua', alias: ['lua'], support: streamSupport(lua) }),
  LanguageDescription.of({ name: 'Diff', alias: ['diff', 'patch'], support: streamSupport(diff) }),
  LanguageDescription.of({ name: 'Dockerfile', alias: ['dockerfile', 'docker'], support: streamSupport(dockerFile) }),
  LanguageDescription.of({ name: 'CMake', alias: ['cmake'], support: streamSupport(cmake) }),
]
