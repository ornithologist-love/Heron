import { toolFileInject, type ToolFileInjected } from '../file-menu.ts'
import type { Context } from '@deepseek-ai/cordis'
import { IconEditOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import type { PropsLocale } from '@deepseek-ai/dsh-client-ui-slots'
import type { ToolCallViewProps } from '../../contract/slots.ts'
import { diffCardModel } from '../models/diff-card-model.ts'
import { toolRowModel } from '../models/tool-call-model.ts'
import { ToolRow } from '../components/ToolRow.tsx'
import { CONVERSATION_NS as NS } from '../../locale.ts'
import css from '../components/ToolRow.module.css'

type FileMutationRowProps = ToolCallViewProps & ToolFileInjected & PropsLocale<'conversation'>
const FILE_MUTATION_ICON = <IconEditOutlineRegular size={14} />

const CONTENT_FIELDS = ['content', 'old_string', 'new_string']
const KILOBYTE = 1024

function externalEditPaths(output: string | null): string[] {
  const paths = new Set<string>()
  for (const row of output?.split('\n') ?? []) {
    // Older activity only retained a basename; it is not reliable enough to open a diff.
    const change = /^(新增|修改|删除|移动) (.+?)(?: · |（未提供)/u.exec(row)
    if (change === null) continue
    const path = change[1] === '移动' ? change[2]?.split(' → ').at(-1) : change[2]
    if (path && !path.startsWith('［工作区外］') && !path.startsWith('…')) paths.add(path)
  }
  return [...paths]
}

/** Kilobytes of decoded input at every stage; null before any content field arrives. */
function contentKilobytes(block: FileMutationRowProps['block']): number | null {
  const { args } = block
  const open = CONTENT_FIELDS.find(key => args.has(key) && !args.complete(key))
  const completed = CONTENT_FIELDS.reduce((total, key) => key !== open && args.complete(key)
    ? total + (args.stringLength(key, { step: KILOBYTE }) ?? 0) : total, 0)
  if (open === undefined) {
    return CONTENT_FIELDS.some(key => args.has(key)) ? Math.ceil(completed / KILOBYTE) : null
  }
  const chars = completed + (args.stringLength(open, { step: KILOBYTE, offset: completed }) ?? 0)
  return Math.ceil(chars / KILOBYTE)
}

/**
 * Shows the path and decoded input size through preparation, execution, and
 * settlement, with the applied diff available once the call settles.
 */
export function FileMutationRow({
  toolName, block, cwd, home, openFile, useContextMenu, sessionId, resolveFilePath, inspect, useDisclosure, t,
}: FileMutationRowProps) {
  const { getTriggerProps } = useContextMenu()
  const model = toolRowModel(toolName, block, cwd, home)
  const diff = diffCardModel(block)
  const hunks = diff?.card.appliedHunks ?? []
  const byPath = new Map<string, { id: string; label: string; from?: string; filePath?: string }>()
  for (const hunk of hunks) {
    const openable = (hunk.newStart === 0 && !hunk.from) || hunk.path.startsWith('［工作区外］') || hunk.path.startsWith('…')
      ? undefined : hunk.path
    const existing = byPath.get(hunk.path)
    if (existing) {
      if (!existing.from && hunk.from) existing.from = hunk.from
      if (!existing.filePath && openable) existing.filePath = openable
    } else {
      byPath.set(hunk.path, { id: hunk.path, label: hunk.path, from: hunk.from ?? undefined, filePath: openable })
    }
  }
  const applied = [...byPath.values()]
  const summary = applied.length === 0 ? model.summary : applied.map(file => file.from ? `${file.from} → ${file.label}` : file.label).join(', ')
  const path = applied.length === 0 ? model.filePath : applied.length === 1 && applied[0]?.from === undefined
    ? applied[0]?.filePath : undefined
  const paths = model.state === 'ok' && diff === null ? externalEditPaths(model.output) : []
  const zh = document.documentElement.lang.toLowerCase().startsWith('zh')
  const compare = paths.length === 0 ? undefined : <div className={css.ioSection}>
    {paths.map(path => <button type="button" className={css.fileLink} key={path}
      onClick={() => { openFile(path, { currentDiff: true }) }}>
      {zh ? '查看当前 Git 差异' : 'View current Git diff'} · {path}
    </button>)}
  </div>
  const kilobytes = contentKilobytes(block)
  const size = kilobytes === null ? null : t('tool.preparing.content', { kilobytes })
  return (
    <ToolRow
      fileContextMenuProps={getTriggerProps(path === undefined ? undefined : () => ({
        kind: 'file', value: { sessionId, path: resolveFilePath(path) },
      }))}
      useDisclosure={useDisclosure}
      t={t}
      variant={model.variant}
      toolName={toolName}
      icon={FILE_MUTATION_ICON}
      title={t(model.titleKey)}
      summary={summary}
      summarySuffix={size !== null && summary !== '' ? size : undefined}
      output={model.output}
      errorSummary={model.errorSummary}
      diff={diff}
      afterOutput={compare}
      state={model.state}
      filePath={path}
      fileTargets={applied.length > 1 || applied[0]?.from !== undefined ? applied : model.fileTargets}
      fileTargetContextMenuProps={target => getTriggerProps(() => ({
        kind: 'file', value: { sessionId, path: resolveFilePath(target) },
      }))}
      onOpenFile={openFile}
      inspect={inspect}
    />
  )
}

/** Registers file-mutation conversation rows. */
export const fileMutationToolview = {
  name: 'file-mutation-toolview',
  inject: ['slots', 'sessions'],
  apply(ctx: Context): void {
    ctx.slots.inject('tool.call.toolview', function* () {
      yield ctx.slots.register({ name: 'tool.call.toolview', key: 'apply_patch', locale: NS, inject: toolFileInject(ctx) }, FileMutationRow)
      yield ctx.slots.register({ name: 'tool.call.toolview', key: 'edit', locale: NS, inject: toolFileInject(ctx) }, FileMutationRow)
      yield ctx.slots.register({ name: 'tool.call.toolview', key: 'write', locale: NS, inject: toolFileInject(ctx) }, FileMutationRow)
    })
  },
}
