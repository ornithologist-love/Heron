import { useRef, useState } from 'react'
import { Menu, IconSettingsOutlineMedium, IconUserOutlineMedium } from '@deepseek-ai/dsh-client-ui-primitives'
import type { InjectFace, PropsLocale, PropsRuntime, PropsRenderSlots } from '@deepseek-ai/dsh-client-ui-slots'
import type { AccountSectionInjected } from './AccountSection.tsx'
import css from './AccountMenu.module.css'

export type AccountMenuProps = PropsRuntime<'settings.launcher'> & PropsRenderSlots<'settings.launcher.notifications'>
  & PropsLocale<'settings.account'> & InjectFace<AccountSectionInjected>

export function AccountMenu({ wide, openSettings, settingsShortcut, useAccount, renderSlot, t }: AccountMenuProps) {
  const configured = useAccount(value => value.state?.configured === true)
  const [open, setOpen] = useState(false)
  const trigger = useRef<HTMLButtonElement>(null)
  return <div className={css.root}>
    <div className={css.notifications}>
      {renderSlot('settings.launcher.notifications', { openAccount: () => openSettings('account') })}
    </div>
    <Menu open={open} side="top" portal autoFocus className={css.anchor}
      anchor={<button ref={trigger} type="button" className={css.trigger} data-collapsed={!wide} aria-label={t('settings')}
        aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(value => !value)}>
        {configured ? <IconUserOutlineMedium size={16} /> : <IconSettingsOutlineMedium size={16} />}
        {wide && <span className={css.label}>{configured ? t('nav') : t('settings')}</span>}
      </button>}
      items={[
        { id: 'account', label: t('nav'), icon: <IconUserOutlineMedium size={16} /> },
        { id: 'settings', label: t('settings'), icon: <IconSettingsOutlineMedium size={16} />,
          ...(settingsShortcut === undefined ? {} : { shortcut: settingsShortcut }) },
      ]}
      onClose={() => setOpen(false)}
      onSelect={id => { setOpen(false); trigger.current?.focus(); openSettings(id === 'account' ? 'account' : undefined) }} />
  </div>
}
