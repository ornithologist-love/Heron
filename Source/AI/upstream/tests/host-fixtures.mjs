// Anchor: Docs/architecture/HOST-INTEGRATION.md
// First-party tests import a few pre-migration modules directly. Resolve their
// value contracts only inside the Node test workers. No app startup or DSH host.
import { readFileSync } from 'node:fs'
import { registerHooks, stripTypeScriptTypes } from 'node:module'

const base = new URL('../../', import.meta.url)
const shell = new URL('packages/dsh-web/shell-src/', base)
const paths = new Map([
  ['@deepseek-ai/dsh-brand', 'packages/dsh-web/wire/brand/index.ts'],
  ['@deepseek-ai/dsh-util-crypto', 'packages/dsh-web/wire/util-crypto/index.ts'],
  ['@deepseek-ai/dsh-util-values', 'packages/dsh-web/wire/util-values/index.ts'],
  ['@common/agents/cli', 'upstream/agents/cli.mjs'],
  ['@common/agent-protocols/local-api', 'upstream/agent-protocols/local-api.mjs'],
  ['@deepseek-ai/cordis', 'packages/dsh-web/shell-src/cordis/index.ts'],
  ['@deepseek-ai/cosmokit', 'packages/dsh-web/shell-src/cosmokit/index.ts'],
  ['@deepseek-ai/schemastery', 'packages/dsh-web/shell-src/schemastery/index.ts'],
  ['@deepseek-ai/cordis-plugin-include', 'tools/identity-migration/profile.mjs'],
  ['@deepseek-ai/dsh-atomic-write', 'tools/identity-migration/atomic-write.ts'],
  ['@deepseek-ai/dsh-llm', 'upstream/tests/contracts/messages.mjs'],
  ['@deepseek-ai/dsh-session', 'upstream/tests/contracts/identifiers.mjs'],
  ['@deepseek-ai/dsh-skill', 'upstream/tests/contracts/identifiers.mjs'],
  ['@deepseek-ai/dsh-web', 'upstream/tests/contracts/providers.mjs'],
])
const typescript = ['cordis/', 'cosmokit/', 'schemastery/'].map(dir => new URL(dir, shell).href)

const roots = ['upstream/', 'packages/dsh-web/'].map(dir => new URL(dir, base).href)

registerHooks({
  resolve(specifier, context, next) {
    const target = paths.get(specifier)
    if (target && roots.some(root => context.parentURL?.startsWith(root)))
      return { url: new URL(target, base).href, shortCircuit: true }
    return next(specifier, context)
  },
  load(url, context, next) {
    // Cordis uses TypeScript parameter properties in its browser sources.
    if (url.endsWith('.ts') && typescript.some(root => url.startsWith(root))) {
      const source = stripTypeScriptTypes(readFileSync(new URL(url), 'utf8'), { mode: 'transform', sourceUrl: url })
      return { format: 'module', source, shortCircuit: true }
    }
    return next(url, context)
  },
})
