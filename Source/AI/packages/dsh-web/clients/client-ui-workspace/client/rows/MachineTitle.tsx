import type { ReactNode } from 'react'
import clsx from 'clsx'
import { IconChevronDownOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import type { WorkspaceBrowserProps } from '../contract/slots.ts'
import css from './WorkspaceBrowser.module.css'

/** Common heading and fold control for the local and external machines. */
export function MachineTitle({ name, icon, toggle, hidden, t }: {
  name: string
  icon?: ReactNode
  toggle?: { expanded: boolean; onClick: () => void } | undefined
  hidden?: boolean
  t: WorkspaceBrowserProps['t']
}) {
  const title = <>
    {icon !== undefined && <span className={css.machineIcon}>{icon}</span>}
    <span className={css.hostName} title={name}>{name}</span>
  </>
  return <h3 className={clsx(css.machineTitle, hidden && css.machineTitleHidden)}>
    {toggle === undefined ? title : <button type="button" className={css.machineToggle}
      aria-expanded={toggle.expanded} aria-label={t(toggle.expanded ? 'machine.collapse' : 'machine.expand', { host: name })}
      onClick={toggle.onClick}>
      <span className={css.machineChevron}><IconChevronDownOutlineRegular size={14} /></span>
      {title}
    </button>}
  </h3>
}
