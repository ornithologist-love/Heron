export function installCapabilities(ctx, host) {
  async function changed() {
    await host.refresh()
    host.emit('plugin-manager/changed')
  }
  ctx.provide('heronCapabilities', {
    local: host.info.chatAccess.workspace,
    subscribe: callback => host.remote.$on('plugin-manager/changed', callback),
    list: signal => host.api('capabilities', undefined, 'GET', signal),
    async setEnabled(name, enabled) {
      const item = host.info.plugins.find(p => p.name === name)
      if (!item || item.required || typeof enabled !== 'boolean') throw Error('capabilities/toggle')
      await host.api('plugins/' + encodeURIComponent(name) + '/' + (enabled ? 'enable' : 'disable'), {})
      await changed()
    },
    async custom(action, input) {
      await host.api('capabilities/custom/' + action, input)
      await changed()
    },
    async login(name, signal) {
      await host.api('capabilities/login', { name }, 'POST', signal)
      await changed()
    },
    async probe(name, signal) {
      return host.api('capabilities/mcp', { name }, 'POST', signal)
    },
    async saveTools(name, rule) {
      await host.api('capabilities/mcp/tools', { name, rule })
    },
  })
}
