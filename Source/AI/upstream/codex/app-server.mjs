import { spawn } from 'node:child_process'
import { commandInvocation, resolveCli } from '@common/agents/cli'
import { createInterface } from 'node:readline'

export class AppServer {
  #child
  #pending = new Map()
  #nextId = 0
  #closed = false

  static async create(callbacks) {
    const program = await resolveCli('codex')
    if (!program) throw Object.assign(Error('找不到 Codex CLI，请在 Agent 工具中安装'), { code: 'CODEX_CLI_MISSING' })
    return new AppServer(program, callbacks)
  }

  constructor(program, { onNotification, onRequest, onClose }) {
    const args = process.platform === 'win32' && /\.cmd$/i.test(program) ? ['app-server'] : ['app-server', '--listen', 'stdio://']
    const command = commandInvocation(program, args)
    this.#child = spawn(command.file, command.args, {
      windowsVerbatimArguments: command.windowsVerbatimArguments,
      stdio: ['pipe', 'pipe', 'pipe'], windowsHide: true, cwd: process.cwd(),
    })
    const lines = createInterface({ input: this.#child.stdout, crlfDelay: Infinity })
    const closed = error => {
      if (this.#closed) return
      this.#closed = true
      lines.close()
      this.#child.kill()
      for (const entry of this.#pending.values()) entry.reject(error)
      this.#pending.clear()
      onClose(error)
    }
    this.#child.stderr.resume()
    this.#child.on('error', closed)
    this.#child.stdin.on('error', closed)
    this.#child.on('close', code => closed(Error(`Codex App Server 已退出（${code ?? 'signal'}）`)))
    lines.on('line', line => {
      let message
      try { message = JSON.parse(line) } catch { return }
      if (message.method) {
        if ('id' in message) onRequest(message)
        else onNotification(message.method, message.params)
        return
      }
      const entry = this.#pending.get(message.id)
      if (!entry) return
      this.#pending.delete(message.id)
      if (message.error) entry.reject(Error(message.error.message))
      else entry.resolve(message.result)
    })
  }

  #write(message) {
    if (this.#closed) throw Error('Codex App Server 已关闭')
    this.#child.stdin.write(JSON.stringify(message) + '\n')
  }

  request(method, params) {
    const id = ++this.#nextId
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(id)
        reject(Error(`Codex 请求超时（${method}）`))
      }, 60_000)
      timer.unref()
      this.#pending.set(id, {
        resolve: value => { clearTimeout(timer); resolve(value) },
        reject: error => { clearTimeout(timer); reject(error) },
      })
      try { this.#write({ id, method, params }) }
      catch (error) {
        this.#pending.get(id).reject(error)
        this.#pending.delete(id)
      }
    })
  }

  async initialize() {
    await this.request('initialize', {
      clientInfo: { name: 'heron_ai', title: 'Heron.AI', version: '1.0.0' },
      capabilities: { experimentalApi: true },
    })
    this.#write({ method: 'initialized' })
  }

  reply(id, result) { this.#write({ id, result }) }
  reject(id, message) { this.#write({ id, error: { code: -32000, message } }) }
  unsupported(id) { this.#write({ id, error: { code: -32601, message: 'Unsupported server request' } }) }
  close() { this.#child.kill() }
}
