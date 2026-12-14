/**
 * Anchor: docs/external-plugin-guide.md#host-侧模型-tool-与会话-tab
 * A global Cordis tool remains visible to an existing standard-preset agent
 * until its plugin unloads. A native DSH tool call reaches that agent's socket.
 */
import { once } from 'node:events'
import { createServer } from 'node:http'
import { Context } from '@deepseek-ai/cordis'
import Group from '@deepseek-ai/cordis-plugin-group'
import Loader from '@deepseek-ai/cordis-plugin-loader'
import AgentRegistry from '@deepseek-ai/dsh-agent'
import AgentLoop from '@deepseek-ai/dsh-agent-loop'
import AgentPresets from '@deepseek-ai/dsh-agent-preset-registry'
import LlmRuntime, { ToolCallId } from '@deepseek-ai/dsh-llm'
import SessionStore, { SessionId } from '@deepseek-ai/dsh-session'
import SessionProjectionRegistry from '@deepseek-ai/dsh-session-projection'
import SystemPrompt from '@deepseek-ai/dsh-system-prompt'
import * as NativeToolExecutor from '@deepseek-ai/dsh-tool-executor-native'
import ToolsService, { defineTool } from '@deepseek-ai/dsh-tools'
import { expect, it, onTestFinished, vi } from 'vitest'
import { WebSocket } from 'ws'
import * as sidebar from '../src/index.ts'
import type { SidebarWebUpgradeRoute } from '../src/context-types.ts'

it('executes a newly loaded host tool in standard, then removes it on unload', async () => {
  const ctx = new Context()
  onTestFinished(() => ctx.fiber.dispose())
  await ctx.plugin(Loader)
  ctx.loader.builtins.group = Group
  await ctx.plugin(LlmRuntime)
  await ctx.plugin(SessionStore)
  await ctx.plugin(SessionProjectionRegistry)
  await ctx.plugin(SystemPrompt, { personaPrefix: '' })
  await ctx.plugin(ToolsService)
  await ctx.plugin(NativeToolExecutor)
  await ctx.plugin(AgentRegistry)
  await ctx.plugin(AgentLoop, { agents: [] })
  await ctx.plugin(AgentPresets, { default: 'standard' })
  await ctx.agentPresets.register({ id: 'standard', plugins: [] })

  let upgrade: SidebarWebUpgradeRoute | undefined
  ctx.provide('connection', { requestRejection: () => undefined })
  ctx.provide('webServer', {
    register: () => () => {},
    registerUpgrade: (route: SidebarWebUpgradeRoute) => {
      if (route.path === '/sidebar/ws/agent-opens') upgrade = route
      return () => {}
    },
  })
  const sidebarFiber = await ctx.plugin({
    inject: sidebar.inject,
    apply(owner) { sidebar.apply(owner as sidebar.Context) },
  })
  const host = ctx.betterSidebarHost
  const sessionId = SessionId('tool-bridge-fixture')
  const { agent } = await ctx.agents.create({
    sessionId,
    setup: async (owner) => {
      await ctx.agentPresets.mount(owner, 'standard')
      owner.tools.register(defineTool({
        name: 'fixture_builtin',
        description: 'A scoped fixture tool.',
        parameters: {},
        output: { schema: { type: 'string' }, render: (_args, value) => [{ type: 'text', text: value }] },
        execute: async () => 'ready',
      }))
    },
  })
  const names = (): string[] => ctx.tools.schemas(agent).map(tool => tool.name)
  expect(names()).toEqual(['fixture_builtin'])
  const onChange = vi.fn()
  ctx.on('tools/change', onChange)

  const external = await ctx.plugin({
    inject: ['tools', 'betterSidebarHost'],
    apply(owner) {
      owner.tools.register(defineTool({
        name: 'fixture_show_result',
        description: 'Show the fixture result.',
        parameters: {},
        output: { schema: { type: 'string' }, render: (_args, value) => [{ type: 'text', text: value }] },
        execute: async (_args, exec) => {
          owner.betterSidebarHost.openTab(exec.agent!.session.id, { type: 'fixture:result', params: { rows: 2 } })
          return 'Two rows found.'
        },
      }))
    },
  })
  expect(onChange).toHaveBeenCalledTimes(1)
  expect(names()).toEqual(['fixture_show_result', 'fixture_builtin'])
  const signal = new AbortController().signal
  const resolve = () => ctx.tools.resolve({ agent, modelSelection: { provider: 'fixture', model: 'fixture' }, signal })
  const toolSet = await resolve()
  expect(ctx.tools.schemas(agent, toolSet).map(tool => tool.name)).toEqual(names())
  const result = await ctx.tools.execute({
    agent, signal, toolSet,
    calls: [{ type: 'tool-call', id: ToolCallId('fixture-call'), name: 'fixture_show_result', arguments: '{}' }],
  })
  expect(result.results[0]?.result).toMatchObject({ isError: false, value: 'Two rows found.' })

  const server = createServer()
  server.on('upgrade', (request, socket, head) => upgrade!.handler(request, socket, head))
  server.listen(0, '127.0.0.1')
  onTestFinished(() => { server.close() })
  await once(server, 'listening')
  const address = server.address()
  if (address === null || typeof address === 'string') throw new Error('Missing fixture address')
  const ws = new WebSocket(`ws://127.0.0.1:${address.port}/sidebar/ws/agent-opens?sessionId=${sessionId}`)
  onTestFinished(() => { ws.terminate() })
  const [frame] = await once(ws, 'message')
  expect(JSON.parse(String(frame))).toMatchObject({
    kind: 'tab', sessionId, tab: { type: 'fixture:result', params: { rows: 2 } },
  })

  await external.dispose()
  expect(onChange).toHaveBeenCalledTimes(2)
  expect(names()).toEqual(['fixture_builtin'])
  expect(ctx.tools.schemas(agent, toolSet).map(tool => tool.name)).toEqual(names())
  toolSet.dispose()
  const next = await resolve()
  expect(ctx.tools.schemas(agent, next).map(tool => tool.name)).toEqual(names())
  next.dispose()
  await sidebarFiber.dispose()
  expect(ctx.get('betterSidebarHost')).toBeUndefined()
  expect(() => host.openTab(sessionId, { type: 'fixture:result' })).toThrow('disposed')
})
