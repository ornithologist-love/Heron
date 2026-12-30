import fs from 'node:fs'
import path from 'node:path'

export function assertPublicPayload(host) {
  const read = name => JSON.parse(fs.readFileSync(path.join(host, name), 'utf8'))
  if (read('plugins.json').plugins.some(p => !['linear-connector', 'notion-connector'].includes(p.name)) ||
      Object.keys(read('provider-catalog.json').providers ?? {}).length) throw Error('Public payload contains private plugins')
  function walk(directory) {
    if (!fs.existsSync(directory)) return
    for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
      const file = path.join(directory, entry.name)
      if (entry.isDirectory()) { walk(file); continue }
      if (!entry.isFile()) throw Error('Public payload contains a non-file input')
      if (/\.(?:pem|crt|pfx|p12|key)$/i.test(entry.name)) throw Error('Public payload contains deployment certificate material: ' + path.relative(host, file))
      if (!/\.(?:json|mjs|js|yaml|yml|md|txt)$/.test(entry.name)) continue
      const text = fs.readFileSync(file, 'utf8')
      if (/-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----/.test(text)) throw Error('Public payload contains private key material')
      if (entry.name.endsWith('.json')) {
        let value; try { value = JSON.parse(text) } catch { continue }
        if (value?.algorithm === 'AES-256-GCM' && value?.ciphertext && value?.nonce)
          throw Error('Public payload contains a deployment credential envelope: ' + path.relative(host, file))
      }
    }
  }
  walk(host)
  console.log('[public-payload] No optional deployment content, credentials or certificates')
}
