// The managed runtime owns all delegation. Do not publish a second scheduler
// or a programmatic tool dispatcher through the native tool bridge.
const orchestration = /^(?:subagent(?:_.*)?|spawn_agent|list_subagent_models|list_agents|wait_agent|interrupt_agent|send_message|team_task_.*|workflow|run_code|spawn|wait|fanout|group_?chat|handoff|continue_?agent|list_?agent_?targets)$/i

function asText(content) {
  if (typeof content === 'string') return content
  return content.map(block => block.type === 'text' ? block.text : '[' + block.type + ']').join('\n')
}

export async function openTools(ctx, { agent, request, reportActivity }) {
  const { provider, model, reasoningEffort, signal } = request
  const context = { agent, modelSelection: { provider, model, reasoningEffort }, signal }
  let toolSet = await ctx.tools.resolve(context)
  const visible = toolSet.view(agent)
  const tools = (request.tools ?? [])
    .filter(({ name }) => visible.has(name) && !orchestration.test(name))
    .map(({ name, description, parameters }) => ({ name, description, parameters }))
  const names = new Set(tools.map(tool => tool.name))

  // Refresh between batches. An ordinary conditional tool never enters through discovery.
  // Keep the original turn's restrictions even if a plugin is reloaded during inference.
  const initial = new Set(visible.keys())
  let discovered = []
  async function refresh() {
    const next = await ctx.tools.resolve(context)
    const schemas = ctx.tools.schemas(agent, next).filter(({ name }) =>
      name.startsWith('mcp__') && !initial.has(name))
    for (const name of discovered) names.delete(name)
    discovered = schemas.map(tool => tool.name)
    for (const name of discovered) names.add(name)
    toolSet.dispose()
    toolSet = next
    return schemas
  }

  return {
    tools,
    refresh,
    async invoke({ callId, name, arguments: args }) {
      signal.throwIfAborted()
      if (!names.has(name) || !toolSet.view(agent).has(name)) return { text: 'Tool unavailable in this turn.', concluded: false, isError: true }
      const report = status => reportActivity({ id: callId, kind: 'tool', title: name, status })
      report('running')
      try {
        // Leave execution, validation and approvals to the scoped DSH pipeline.
        // Do not append DSH tool/result events to an external Agent's transcript.
        const batch = await ctx.tools.execute({
          agent, signal, toolSet,
          calls: [{ type: 'tool-call', id: callId, name, arguments: JSON.stringify(args) }],
        })
        signal.throwIfAborted()
        const { result } = batch.results[0]
        const text = [asText(result.content), ...batch.additionalContexts.map(message => asText(message.content))]
          .filter(Boolean).join('\n')
        report(result.isError ? 'failed' : 'completed')
        return { text, concluded: batch.concluded, isError: result.isError }
      } catch (error) {
        report(signal.aborted ? 'interrupted' : 'failed')
        throw error
      }
    },
    dispose() { names.clear(); toolSet.dispose() },
  }
}
