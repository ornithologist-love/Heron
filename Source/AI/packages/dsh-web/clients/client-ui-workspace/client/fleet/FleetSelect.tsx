import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import {
  Button, IconCheckOutlineRegular, IconChevronDownOutlineRegular, IconDataOutlineRegular, IconSearchOutlineRegular,
  Input, Menu, MenuGroup, MenuItemButton, observeStickyMenuGroups,
} from '@deepseek-ai/dsh-client-ui-primitives'
import { ProviderIcon } from '../../../client-ui-settings-models/client/ProviderIcon.tsx'
import type { ProviderIconConfig } from '../../../client-ui-settings-models/onboarding-config.ts'
import { modelBrand } from '../../../providers/model-family.mjs'
import { type Label, type Model } from './store.ts'
import css from './FleetSelect.module.css'

export function ModelMark({ model }: { model?: Model }) {
  const icons = (globalThis as { __HERON_PROVIDER_ICONS__?: Record<string, ProviderIconConfig> }).__HERON_PROVIDER_ICONS__
  const brand = model && (modelBrand(model.model) ?? modelBrand(model.modelName))
  const icon = model && icons && ((brand && icons[brand]) || icons[model.model] || icons[model.provider])
  return icon ? <ProviderIcon icon={icon} /> : <IconDataOutlineRegular size={16} />
}

export type Option = { id: string; label: string; group?: string; hint?: string; icon?: ReactNode; disabled?: string }

// Use the same menu overlay, keyboard behavior, and sticky provider groups as the composer.
export function FleetSelect({ t, label, value, options, onChange, disabled = false }: {
  t(key: Label): string; label: 'model' | 'workspace' | 'main' | 'join'; value: string; options: Option[]
  onChange(id: string): void; disabled?: boolean
}) {
  const [open, setOpen] = useState(false)
  const [search, setSearch] = useState('')
  const [limit, setLimit] = useState(50)
  const anchor = useRef<HTMLButtonElement>(null)
  const input = useRef<HTMLInputElement>(null)
  const viewport = useRef<HTMLDivElement>(null)
  const uid = useId()
  const selected = options.find(o => o.id === value)
  const query = search.trim().toLowerCase()
  const groups = new Map<string, Option[]>()
  let matches = 0
  if (open) for (const item of options) {
    if (query && ![item.group, item.label, item.hint].join(' ').toLowerCase().includes(query)) continue
    if (label === 'main' && ++matches > limit && item.id !== value) continue
    const name = item.group ?? ''
    if (!groups.has(name)) groups.set(name, [])
    groups.get(name)!.push(item)
  }
  const searchable = label === 'model' || options.length > 6
  const close = () => { setOpen(false); setSearch(''); setLimit(50) }
  useEffect(() => {
    if (!open || !viewport.current) return
    const body = viewport.current
    const current = body.querySelector<HTMLElement>('[aria-current]')
    if (!query) current?.scrollIntoView({ block: 'center' })
    else body.scrollTop = 0
    return observeStickyMenuGroups(body)
  }, [open, query])
  useEffect(() => {
    if (open && searchable) input.current?.focus({ preventScroll: true })
  }, [open, searchable])
  const select = (id: string) => { onChange(id); close(); anchor.current?.focus({ preventScroll: true }) }
  const display = selected ? [selected.group, selected.label].filter(Boolean).join(' / ') : t('first')
  const row = (item: Option) => (
    <MenuItemButton key={item.id} onSelect={() => select(item.id)} current={value === item.id}
      icon={item.icon} disabled={!!item.disabled} disabledReason={item.disabled}>
      <span className={css.option} title={item.hint || item.label}>
        <span>{item.label}{item.hint && <small>{item.hint}</small>}</span>
        {item.id === value && <IconCheckOutlineRegular size={16} />}
      </span>
    </MenuItemButton>
  )
  return <div className={css.field}>
    {label !== 'main' && <label htmlFor={uid}>{t(label)}</label>}
    <Menu open={open} onClose={close} portal compact minWidthFromAnchor align={label === 'model' ? 'end' : 'start'}
      autoFocus={!searchable} className={css.anchor} listClassName={css.menu}
      anchor={<Button variant="outline" ref={anchor} id={uid} className={css.trigger} title={display} aria-label={t(label) + ' · ' + display} aria-haspopup="menu"
        aria-expanded={open} disabled={disabled || !options.length}
        onClick={() => open ? close() : setOpen(true)}
        onKeyDown={event => {
          if (!open && event.key === 'ArrowDown') { event.preventDefault(); setOpen(true) }
        }}>
        {selected?.icon}<span>{display}</span><IconChevronDownOutlineRegular size={14} />
      </Button>}>
      {open && <>
        {searchable && <Input ref={input} className={css.search} icon={<IconSearchOutlineRegular size={16} />}
          aria-label={t('filter')} placeholder={t(label === 'model' ? 'searchModel' : label === 'workspace' ? 'searchWorkspace' : 'filter')}
          value={search} onChange={e => { setSearch(e.target.value); setLimit(50) }}
          onKeyDown={e => {
            if (e.nativeEvent.isComposing) return
            if (e.key === 'Enter') {
              e.preventDefault()
              viewport.current?.querySelector<HTMLButtonElement>('button:not(:disabled)')?.click()
            }
            if (!['ArrowUp','ArrowDown','Escape','Tab'].includes(e.key)) e.stopPropagation()
          }} />}
        <div ref={viewport} className={css.viewport}>
          {Array.from(groups, ([name, items]) => name ? <MenuGroup key={name} label={name}>{items.map(row)}</MenuGroup> : items.map(row))}
          {matches > limit && <MenuItemButton onSelect={() => setLimit(limit + 50)}>{t('more')}</MenuItemButton>}
          {!groups.size && <div className={css.empty}>{t(label === 'model' ? 'noModels' : label === 'workspace' ? 'noWorkspace' : 'empty')}</div>}
        </div>
      </>}
    </Menu>
  </div>
}
