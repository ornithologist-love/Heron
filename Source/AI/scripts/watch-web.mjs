import { watch } from 'node:fs'
import { readFile } from 'node:fs/promises'
import { createHash } from 'node:crypto'
import path from 'node:path'
import { buildClients } from './build-web-clients.mjs'
import { themeFile } from './heron-theme.mjs'
import modules from '../packages/dsh-web/clients.json' with { type: 'json' }

const www = process.argv[2]
const clients = path.resolve('packages/dsh-web/clients')
const revisions = new Map()
const pending = new Set()
let timer, running = false
process.stdin.on('end', () => process.exit()).resume()

async function rebuild() {
  if (running) return
  running = true
  try {
    while (pending.size) {
      const [row] = pending
      pending.delete(row)
      try {
        const publish = async (Id, Code) => {
          const hash = text => createHash('sha256').update(text).digest('hex').slice(0, 16)
          const Rev = hash(Code)
          const previous = revisions.get(Id) ?? hash(await readFile(path.join(www, 'plugins', Id, 'client.js')))
          if (Rev === previous) return
          revisions.set(Id, Rev)
          process.stdout.write(JSON.stringify({ Id, Rev, Code }) + '\n')
        }
        if (row.product) await publish(row.id, await readFile(row.product, 'utf8'))
        else await buildClients(publish, {}, [row])
      } catch (error) { console.error('[HMR]', row.id, error.message) }
    }
  } finally { running = false }
}

watch(themeFile, () => {
  pending.add(modules.find(row => row.id === '@deepseek-ai/dsh-client-ui-theme'))
  clearTimeout(timer)
  timer = setTimeout(rebuild, 150)
})

watch(clients, { recursive: true }, (_, file) => {
  if (!file || !/\.(?:[cm]?[jt]sx?|css|svg|webp)$/.test(file)) return
  const owner = file.split(path.sep)[0]
  for (const row of modules)
    if (!row.immediately && row.entry.split('/')[0] === owner) pending.add(row)
  clearTimeout(timer)
  timer = setTimeout(rebuild, 150)
})

const product = process.argv[3]
if (product) {
  const manifest = async dir => JSON.parse(await readFile(path.join(dir, 'package.json'), 'utf8'))
  for (const name of (await manifest(product)).heronAI.managed.web) {
    const dir = path.join(product, name)
    const row = { id: (await manifest(dir)).name, product: path.join(dir, 'client.js') }
    watch(dir, (_, file) => {
      if (file !== 'client.js') return
      pending.add(row)
      clearTimeout(timer)
      timer = setTimeout(rebuild, 150)
    })
  }
}
