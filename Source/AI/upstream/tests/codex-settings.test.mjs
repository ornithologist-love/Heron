// Anchor: Docs/architecture/extensions.md#本机-agent
import assert from 'node:assert/strict'
import { Readable } from 'node:stream'
import test from 'node:test'
import { registerSettings } from '../codex/settings.mjs'

test('account operations accept only authenticated local-owner JSON requests', async () => {
  let handler, logins = 0
  registerSettings({ inject() {}, effect: effect => effect(),
    connection: { admit: req => ({ peer: { principal: { kind: req.principal } } }) },
    webServer: { register: route => { handler = route.handler } },
  }, { status: async () => ({ account: null }), login: async () => { logins++; return { loginId: 'isolated-login' } } })
  async function request({ method = 'POST', principal = 'owner', address = '127.0.0.1', headers = {}, body = { action: 'login' } } = {}) {
    const req = Readable.from([Buffer.from(JSON.stringify(body))])
    Object.assign(req, { method, principal, headers: { 'content-type': 'application/json', ...headers }, socket: { remoteAddress: address } })
    let status, result
    await handler(req, { writeHead: code => { status = code }, end: value => { result = JSON.parse(value) } })
    return { status, result }
  }
  assert.deepEqual(await request({ method: 'GET' }), { status: 200, result: { account: null } })
  for (const input of [{ principal: 'guest' }, { address: '192.0.2.10' }, { headers: { 'sec-fetch-site': 'cross-site' } }, { headers: { 'x-dsh-model-remote': 'fixture' } }]) {
    assert.equal((await request(input)).status, 403)
  }
  assert.equal(logins, 0)
  assert.equal((await request({ headers: { 'content-type': 'text/plain' } })).status, 415)
  assert.equal((await request({ body: { action: 'unknown' } })).status, 400)
  assert.equal((await request()).result.result.loginId, 'isolated-login')
  assert.equal(logins, 1)
})
