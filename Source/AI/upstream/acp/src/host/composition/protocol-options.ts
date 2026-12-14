/** Translate ACP controls without moving model/reasoning selection out of the model picker. */
import type { AgentSessionOption } from '@deepseek-ai/dsh-agent'
import type { AcpAgentSessionSnapshotView, AcpAgentSessionOptionWrite } from '../../contract/remote.ts'
import { isAcpModelOrReasoningOption, normalizeAcpConfigOptionKey } from '../../contract/config-options.ts'

type Controls = Pick<AcpAgentSessionSnapshotView, 'configOptions' | 'modes' | 'currentModeId'>

const permissionKeys = new Set(['mode', 'agent_mode', 'agentmode', 'permission_mode', 'permissionmode', 'approval_mode', 'approvalmode'])

function isNativePermissionOption(option: { id: string; category?: string | null }): boolean {
  const category = normalizeAcpConfigOptionKey(option.category ?? '')
  return permissionKeys.has(normalizeAcpConfigOptionKey(option.id)) || permissionKeys.has(category)
    || category === 'permission' || category === 'approval'
}

export function isNativePermissionWrite(
  choice: AcpAgentSessionOptionWrite,
  options?: readonly { id: string; category?: string | null }[] | null,
): boolean {
  return choice.kind === 'mode' || isNativePermissionOption(options?.find(option => option.id === choice.id) ?? choice)
}

export function sessionOptionDeclarations(source: Controls, hostOwnsPermissions = false): AgentSessionOption[] {
  const result: AgentSessionOption[] = []
  let hasMode = false
  for (const option of source.configOptions ?? []) {
    if (isAcpModelOrReasoningOption(option) || (hostOwnsPermissions && isNativePermissionOption(option))) continue
    hasMode ||= normalizeAcpConfigOptionKey(option.id) === 'mode' || normalizeAcpConfigOptionKey(option.category ?? '') === 'mode'
    const id = 'config/' + option.id
    if (option.type === 'boolean') result.push({ id, label: option.name, kind: 'toggle', default: option.currentValue })
    else result.push({ id, label: option.name, kind: 'enum', default: option.currentValue,
      values: option.options.flatMap(entry => 'options' in entry ? entry.options : [entry]).map(entry => ({ id: entry.value, label: entry.name })) })
  }
  if (!hostOwnsPermissions && !hasMode && source.currentModeId !== null && source.modes?.length) result.push({
    id: 'mode', label: 'Mode', kind: 'enum', default: source.currentModeId,
    values: source.modes.map(mode => ({ id: mode.id, label: mode.name })),
  })
  return result
}

export function sessionOptionWrite(id: string, value: string | boolean): AcpAgentSessionOptionWrite {
  if (id === 'mode' && typeof value === 'string') return { kind: 'mode', id: value }
  if (id.startsWith('config/')) return { kind: 'config', id: id.slice(7), value }
  throw new Error('Unsupported ACP session option')
}

export function selectedSessionOptions(values: Readonly<Record<string, string | boolean>>): AcpAgentSessionOptionWrite[] {
  return Object.entries(values).map(([id, value]) => sessionOptionWrite(id, value))
}
