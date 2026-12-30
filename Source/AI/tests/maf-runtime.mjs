import { statSync } from 'node:fs'
import { fileURLToPath } from 'node:url'

// A missing host invalidates the run. Only platform-specific capabilities may be skipped.
export function runtimeBinary({ appHost = false, override } = {}) {
  const name = appHost ? 'Heron.AI.MAF.exe' : 'Heron.AI.MAF.dll'
  const file = override || fileURLToPath(new URL('../dist/Runtime/' + name, import.meta.url))
  if (!statSync(file, { throwIfNoEntry: false })?.isFile())
    throw new Error(override ? 'Invalid HERON_TEST_RUNTIME_DLL' : 'Missing ' + name + '. Run npm run build first.')
  return file
}
