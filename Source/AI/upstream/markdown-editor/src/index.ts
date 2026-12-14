import { createHash } from 'node:crypto'
import { readFile, stat } from 'node:fs/promises'
import type { IncomingMessage, ServerResponse } from 'node:http'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const LIB_DIR = dirname(fileURLToPath(import.meta.url))
const CHUNK_FILE = join(LIB_DIR, 'client-crepe.js')
const CHUNK_ROUTE = '/heron-ai-markdown-editor/crepe.js'

interface WebServerService {
  register(route: {
    kind: 'exact'
    path: string
    handler: (req: IncomingMessage, res: ServerResponse) => Promise<void> | void
  }): () => void
}

interface HostContext {
  inject(deps: readonly string[], callback: (ctx: {
    webServer: WebServerService
    effect(fn: () => (() => void) | void, label?: string): void
  }) => void): void
}

let cached: { mtimeMs: number; size: number; etag: string } | undefined

async function readChunkMeta(): Promise<{ etag: string; size: number } | undefined> {
  try {
    const info = await stat(CHUNK_FILE)
    if (cached !== undefined && cached.mtimeMs === info.mtimeMs && cached.size === info.size) {
      return { etag: cached.etag, size: info.size }
    }
    const body = await readFile(CHUNK_FILE)
    const etag = `"${createHash('sha1').update(body).digest('hex').slice(0, 12)}"`
    cached = { mtimeMs: info.mtimeMs, size: info.size, etag }
    return { etag, size: info.size }
  } catch {
    return undefined
  }
}

/** Serve the lazy Milkdown Crepe chunk on demand so cold page load skips the multi-MB editor bundle. */
export function apply(ctx: HostContext): void {
  ctx.inject(['webServer'], (child) => {
    child.effect(() => child.webServer.register({
      kind: 'exact',
      path: CHUNK_ROUTE,
      async handler(req, res) {
        if (req.headers['sec-fetch-site'] === 'cross-site') {
          res.writeHead(403)
          res.end('forbidden')
          return
        }
        if (req.method !== 'GET' && req.method !== 'HEAD') {
          res.writeHead(405)
          res.end()
          return
        }
        const meta = await readChunkMeta()
        if (meta === undefined) {
          res.writeHead(404)
          res.end('not found')
          return
        }
        if (req.headers['if-none-match'] === meta.etag) {
          res.writeHead(304, { 'cache-control': 'no-cache', etag: meta.etag })
          res.end()
          return
        }
        if (req.method === 'HEAD') {
          res.writeHead(200, {
            'content-type': 'text/javascript; charset=utf-8',
            'cache-control': 'no-cache',
            etag: meta.etag,
            'content-length': String(meta.size),
          })
          res.end()
          return
        }
        try {
          const body = await readFile(CHUNK_FILE)
          res.writeHead(200, {
            'content-type': 'text/javascript; charset=utf-8',
            'cache-control': 'no-cache',
            etag: meta.etag,
          })
          res.end(body)
        } catch {
          res.writeHead(404)
          res.end('not found')
        }
      },
    }), 'markdown-editor: lazy crepe chunk')
  })
}
