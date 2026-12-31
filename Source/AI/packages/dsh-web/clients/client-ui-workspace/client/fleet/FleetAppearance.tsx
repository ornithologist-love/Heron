import {
  Button, IconBranchOutlineRegular, IconChecklistOutlineRegular, IconCodeOutlineRegular, IconDatabaseOutlineRegular,
  IconGlobeOutlineRegular, IconLayersOutlineRegular, IconShieldOutlineRegular, IconUsersOutlineRegular,
} from '@deepseek-ai/dsh-client-ui-primitives'
import type { IconChoice, PickIcon } from '../presentation.ts'
import type { FleetAppearance, Label } from './store.ts'
import css from './FleetAppearance.module.css'

const glyphs = {
  layers: IconLayersOutlineRegular, users: IconUsersOutlineRegular, code: IconCodeOutlineRegular,
  branch: IconBranchOutlineRegular, globe: IconGlobeOutlineRegular, database: IconDatabaseOutlineRegular,
  checklist: IconChecklistOutlineRegular, shield: IconShieldOutlineRegular,
}
const presetKeys = Object.keys(glyphs) as (keyof typeof glyphs)[]

export function randomFleetIcon(): FleetAppearance {
  const key = presetKeys[Math.floor(Math.random() * presetKeys.length)]!
  return withIcon(undefined, { kind: 'preset', key })
}

const colors = {
  defaultColor: null, teal: '#168574', green: '#4E8B3F', blue: '#3879CC', purple: '#8060CA',
  rose: '#C34D78', orange: '#CE6033', amber: '#AB791C',
}

export function FleetMark({ value, size = 22 }: { value?: FleetAppearance; size?: number }) {
  const { icon, color } = value ?? {}
  const image = icon?.startsWith('data:image/png;base64,') ? icon : undefined
  const Glyph = icon && Object.hasOwn(glyphs, icon) ? glyphs[icon as keyof typeof glyphs] : glyphs.layers
  return <span className={css.mark} aria-hidden="true" data-tinted={!!color}
    style={{ width: size, height: size, backgroundColor: color || undefined }}>
    {image ? <img alt="" src={image} /> : <Glyph size={Math.round(size * 0.65)} />}
  </span>
}

function currentIcon({ icon, iconLabel }: FleetAppearance): IconChoice | null {
  if (!icon) return null
  if (!icon.startsWith('data:image/png;base64,')) return { kind: 'preset', key: icon }
  if (iconLabel?.emoji) return { kind: 'emoji', emoji: iconLabel.emoji, src: icon }
  if (iconLabel?.text && iconLabel.color) return { kind: 'text', text: iconLabel.text, color: iconLabel.color, src: icon }
  return { kind: 'image', src: icon }
}

function withIcon(color: FleetAppearance['color'], choice: IconChoice | null): FleetAppearance {
  if (!choice) return { color }
  switch (choice.kind) {
    case 'preset': return { color, icon: choice.key === 'layers' ? null : choice.key }
    case 'image': return { color, icon: choice.src }
    case 'emoji': return { color, icon: choice.src, iconLabel: { emoji: choice.emoji } }
    case 'text': return { color, icon: choice.src, iconLabel: { text: choice.text, color: choice.color } }
  }
}

export function FleetStyle({ t, title, value, pickIcon, change, busy, error }: {
  t(key: Label): string; title: string; value: FleetAppearance; pickIcon: PickIcon; change(next: FleetAppearance): void
  busy(loading: boolean): void; error(message: string): void
}) {
  async function editIcon() {
    busy(true)
    error('')
    try {
      const result = await pickIcon({
        title, heading: t('avatar'), icon: currentIcon(value), presetTitle: t('icon'),
        presets: presetKeys.map(key => {
          const Glyph = glyphs[key]
          return { key, label: t(key), render: size => <Glyph size={size} /> }
        }),
      })
      if (result) change(withIcon(value.color, result.icon))
    } catch (reason) {
      error(reason instanceof Error && reason.message || t('avatarError'))
    } finally {
      busy(false)
    }
  }
  return <div className={css.line}>
    <Button size="sm" onClick={editIcon}>
      <span className={css.avatar}><FleetMark value={value} size={24} />{t('editAvatar')}</span>
    </Button>
    <div className={css.options} role="group" aria-label={t('color')}>
      <span>{t('color')}</span>
      {(Object.keys(colors) as (keyof typeof colors)[]).map(key =>
        <button type="button" key={key} aria-label={t(key)} title={t(key)} className={css.swatch}
          aria-pressed={(value.color ?? null) === colors[key]}
          onClick={() => change({ icon: value.icon, iconLabel: value.iconLabel, color: colors[key] })}>
          <i style={{ backgroundColor: colors[key] ?? undefined }} />
        </button>)}
    </div>
  </div>
}
