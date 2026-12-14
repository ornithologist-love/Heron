export function installCapabilities(ctx, host) {
  async function changed() {
    await host.refresh()
    host.emit('plugin-manager/changed')
  }
  ctx.provide('heronCapabilities', {
    local: !host.info.gatewayOnly,
    subscribe: callback => host.remote.$on('plugin-manager/changed', callback),
    list: signal => host.api('capabilities', undefined, 'GET', signal),
    async setEnabled(name, enabled) {
      const result = await host.remote.pluginManager.setBundleEnabled(name, enabled)
      if (!result.ok) throw Error('capabilities/toggle')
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
      return (await host.api('capabilities/mcp', { name }, 'POST', signal)).tools
    },
  })
}
