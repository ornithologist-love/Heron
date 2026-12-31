import React from 'react'
import { ICON_SIZE, imageIcon, renderIcon } from '../client-ui-workspace/client/icon-image.ts'

export const inject = ['managedHost', 'workspaces', 'workspacePresentation', 'slots']

export async function apply(ctx) {
  const h = React.createElement
  const { api, info } = ctx.managedHost
  const sessionSections = new Set()
  const listeners = new Set()
  const subscribe = listener => { listeners.add(listener); return () => listeners.delete(listener) }
  const notify = () => { for (const listener of listeners) listener() }
  let hostPresentation, error = '', settings = {}, writes = Promise.resolve()
  const presetIcon = row => typeof hostPresentation?.presetIcon === 'function' ? hostPresentation.presetIcon(row) : hostPresentation?.presetIcon
  const decorationKey = target => target.kind === 'local' ? 'local:' + target.workspaceId : 'external:' + target.key

  // The loopback origin changes between launches. The host owns the decorations,
  // while the WorkspaceController still owns folders, rename and session order.
  async function load() {
    if (info.gatewayOnly) return
    try {
      settings = await api('workspace-decorations')
      error = ''
    } catch (failure) { error = failure.message }
  }
  await load()
  const update = change => {
    writes = writes.then(async () => {
      const next = change(settings)
      if (!info.gatewayOnly) await api('workspace-decorations', next, 'PUT')
      settings = next
      error = ''
    }).catch(failure => { error = failure.message }).then(publish)
  }
  const setMachineExpanded = (id, expanded) => update(current => id === undefined
    ? { ...current, localMachineExpanded: expanded }
    : { ...current, expandedMachines: { ...current.expandedMachines, [id]: expanded } })
  const saveDecoration = (target, change) => update(current => {
    const key = decorationKey(target)
    const decorations = { ...current.decorations }
    const item = { ...decorations[key], ...change }
    for (const field in item) if (item[field] === undefined) delete item[field]
    if (Object.keys(item).length) decorations[key] = item
    else delete decorations[key]
    return { ...current, decorations }
  })

  let iconEditor = null
  const iconEditorSnapshot = () => iconEditor
  const openIconEditor = (target, title) => { iconEditor = { target, title, icon: settings.decorations?.[decorationKey(target)]?.icon }; notify() }
  const pickIcon = async options => {
    const native = globalThis.dshDesktop?.pickSidebarIcon
    if (native) {
      const result = await native({ ...options, presets: options.presets.map(({ key, label }) => ({ key, label })) })
      if (result !== undefined) return result
    }
    if (iconEditor) return null
    return new Promise(resolve => { iconEditor = { ...options, resolve }; notify() })
  }
  const userIcon = (key, title) => {
    const icon = settings.decorations?.[key]?.icon
    return icon ? { src: icon.src, alt: title || '工作区', title: title || undefined } : undefined
  }
  const externalItems = () => Object.entries(settings.decorations ?? {}).filter(([key]) => key.startsWith('external:')).map(([key, value]) => ({
    key: key.slice('external:'.length), ...(value.pinned ? { pinned: true } : {}),
    ...(value.icon ? { icon: { src: value.icon.src, alt: '工作区' } } : {}),
  }))
  const displaySnapshot = () => {
    const classified = [...sessionSections].map(source => source.getSnapshot().classifiedSessionIds).filter(Array.isArray)
    return {
      ungrouped: hostPresentation?.ungrouped ?? 'group',
      unboundWorkspaceId: ctx.managedHost.unboundWorkspaceId,
      newSession: info.models.length ? hostPresentation?.newSession ?? 'inherit' : 'inherit',
      machineExpansion: { local: settings.localMachineExpanded !== false, hosts: settings.expandedMachines ?? {}, setExpanded: setMachineExpanded },
      excludedSessionIds: [...new Set([...sessionSections].flatMap(source => source.getSnapshot().excludedSessionIds))],
      ...(classified.length ? { classifiedSessionIds: classified.reduce((left, right) => left.filter(id => right.includes(id))) } : {}),
      items: info.workspaces.map(row => {
        const preset = row.source && row.source !== '$local'
        const key = 'local:' + row.id
        const own = settings.decorations?.[key]
        const custom = userIcon(key, row.name)
        const icon = custom ?? (preset ? presetIcon(row) : undefined)
        return { workspaceId: row.id, pinned: Boolean(preset) || own?.pinned === true, ...(preset ? { pinLocked: true } : {}),
          ...(icon ? { icon: custom ? icon : { ...icon,
            title: [row.name, ...row.roots.map(root => `${root.label}: ${root.path}`)].join('\n'),
            ariaLabel: `${icon.alt} 工作区，关联目录：` + row.roots.map(root => root.label).join('、') } } : {}) }
      }),
      externalItems: externalItems(),
      layout: 'cards',
      setWorkspacePinned: (target, pinned) => saveDecoration(target, { pinned: pinned || undefined }),
      editWorkspaceIcon: openIconEditor, pickIcon,
    }
  }
  let presentation = displaySnapshot()
  function publish() { presentation = displaySnapshot(); notify() }
  ctx.provide('projectWorkspaces', {
    registerSessionSection(source) {
      sessionSections.add(source)
      const unsubscribe = source.subscribe(() => publish())
      publish()
      return () => { unsubscribe(); sessionSections.delete(source); publish() }
    },
    registerHostPresentation(value) {
      if (hostPresentation) throw Error('Workspace host presentation already registered')
      hostPresentation = value; publish()
      return () => { if (hostPresentation === value) { hostPresentation = undefined; publish() } }
    },
  })
  ctx.effect(() => ctx.workspacePresentation.register({ subscribe, getSnapshot: () => presentation }))
  ctx.effect(() => ctx.workspaces.list.subscribe(publish))
  ctx.effect(() => {
    const reload = () => { writes = writes.then(load).then(publish) }
    window.addEventListener('heron-workspaces-changed', reload)
    return () => window.removeEventListener('heron-workspaces-changed', reload)
  })

  function Icon({ kind, ...props }) {
    const paths = kind === 'close' ? ['m6 6 12 12', 'M18 6 6 18']
      : ['M3 7V5a2 2 0 0 1 2-2h5l2 3h7a2 2 0 0 1 2 2v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Z', 'M3 9h18']
    return h('svg', { viewBox: '0 0 24 24', width: 22, height: 22, fill: 'none', stroke: 'currentColor', strokeWidth: 1.6,
      strokeLinecap: 'round', strokeLinejoin: 'round', 'aria-hidden': true, ...props }, paths.map((d, index) => h('path', { d, key: index })))
  }

  const ICON_EMOJIS = ['🍜', '🎮', '🧪', '🛠️', '🚀', '📦', '🧩', '🔥', '🌲', '🏠', '🤖', '📊', '🎨', '⚙️', '🧠', '📝']
  const ICON_COLORS = ['#2f9e64', '#2f6fde', '#8b44ac', '#d9822b', '#d64545', '#3a3a42']
  const textIcon = (text, color) => renderIcon(g => {
    g.fillStyle = color
    g.beginPath(); g.roundRect(0, 0, ICON_SIZE, ICON_SIZE, 14); g.fill()
    g.fillStyle = '#fff'; g.textAlign = 'center'; g.textBaseline = 'middle'
    g.font = `700 ${[...text].length > 1 ? 26 : 36}px "Segoe UI","Microsoft YaHei UI",sans-serif`
    g.fillText(text, ICON_SIZE / 2, ICON_SIZE / 2 + 2)
  })
  const emojiIcon = emoji => renderIcon(g => {
    g.textAlign = 'center'; g.textBaseline = 'middle'
    g.font = '50px "Segoe UI Emoji","Apple Color Emoji","Noto Color Emoji",sans-serif'
    g.fillText(emoji, ICON_SIZE / 2, ICON_SIZE / 2 + 3)
  })
  const textDecoration = (value, color) => {
    const text = [...value.trim()].slice(0, 2).join('')
    return text ? { kind: 'text', text, color, src: textIcon(text, color) } : undefined
  }
  const emojiDecoration = emoji => ({ kind: 'emoji', emoji, src: emojiIcon(emoji) })
  const imageDecoration = async file => ({ kind: 'image', src: await imageIcon(file, {
    invalid: '请选择图片文件', size: '图片不能超过 4 MB', decode: '图片无法读取',
  }) })
  // Native and Web editors use the same rasterizer and serialized workspace updates.
  ctx.effect(() => {
    if (globalThis.location?.hash !== '#heron-ai-view=hosted' && globalThis.location?.hash !== '#heron-ai-view=dock') return
    const handle = event => {
      const { id, edit, preview } = event.detail
      if (!preview && !ctx.workspaces.list.getSnapshot().items.some(row => row.workspaceId === id)) return
      const target = { kind: 'local', workspaceId: id }
      const current = () => settings.decorations?.[decorationKey(target)]?.icon
      event.preventDefault()
      event.detail.result = (async () => {
        if (!edit) return { colors: ICON_COLORS, emojis: ICON_EMOJIS, icon: current() }
        let icon
        switch (edit.kind) {
          case 'text':
            icon = textDecoration(edit.text, edit.color)
            if (!icon) return { icon: current() }
            break
          case 'emoji': icon = emojiDecoration(edit.emoji); break
          case 'image': {
            const bytes = Uint8Array.from(atob(edit.data), c => c.charCodeAt(0))
            icon = await imageDecoration(new Blob([bytes], { type: edit.type }))
            break
          }
          case 'reset': break
          default: throw Error('未知的图标类型')
        }
        if (preview) return { icon }
        saveDecoration(target, { icon })
        await writes
        if (error) throw Error(error)
        return { icon: current() }
      })()
    }
    window.addEventListener('heron-sidebar-icon', handle)
    return () => window.removeEventListener('heron-sidebar-icon', handle)
  })
  function IconEditor({ editor }) {
    const dialog = React.useRef(null)
    const fileInput = React.useRef(null)
    const presets = editor.presets ?? []
    const tabs = [['image', '图片'], ['emoji', 'Emoji'], ['text', '文字']]
    if (presets.length) tabs.unshift(['preset', editor.presetTitle])
    const [tab, setTab] = React.useState(editor.icon?.kind ?? tabs[0][0])
    const [icon, setIcon] = React.useState(editor.icon)
    const [text, setText] = React.useState(editor.icon?.kind === 'text' ? editor.icon.text : [...(editor.title || '工')][0])
    const [color, setColor] = React.useState(editor.icon?.color ?? ICON_COLORS[0])
    const [error, setError] = React.useState('')
    const [over, setOver] = React.useState(false)
    React.useEffect(() => { dialog.current.showModal(); return () => dialog.current?.close() }, [])
    const [loading, setLoading] = React.useState(false)
    const preset = presets.find(p => p.key === icon?.key) ?? presets[0]
    const close = result => { iconEditor = null; notify(); editor.resolve?.(result) }
    const apply = value => {
      setIcon(value)
      setError('')
      if (editor.target) saveDecoration(editor.target, { icon: value })
    }
    const pickFile = async file => {
      if (!file || loading) return
      setLoading(true)
      try {
        const next = await imageDecoration(file)
        if (iconEditor === editor) apply(next)
      } catch (failure) { setError(failure.message) }
      finally { setLoading(false) }
    }
    const applyText = (value, nextColor) => { const icon = textDecoration(value, nextColor); if (icon) apply(icon) }
    return h('dialog', { ref: dialog, className: 'heron-ai-icon-editor', 'aria-labelledby': 'heron-ai-icon-editor-title',
      onCancel: event => { event.preventDefault(); close(null) } },
      h('header', null,
        h('span', { className: 'heron-ai-icon-preview' }, icon?.src ? h('img', { src: icon.src, alt: '' }) : preset ? preset.render(22) : h(Icon, { kind: 'folder' })),
        h('div', null, h('h2', { id: 'heron-ai-icon-editor-title' }, editor.heading ?? '工作区图标'), h('p', null, editor.title)),
        h('button', { type: 'button', className: 'heron-ai-project-close', 'aria-label': '关闭', onClick: () => close(null) }, h(Icon, { kind: 'close' }))),
      h('div', { className: 'heron-ai-icon-tabs', role: 'tablist' }, tabs.map(([id, label]) =>
        h('button', { key: id, type: 'button', role: 'tab', disabled: loading, 'aria-selected': tab === id, onClick: () => setTab(id) }, label))),
      tab === 'preset' ? h('div', { className: 'heron-ai-icon-emojis' }, presets.map(item =>
        h('button', { key: item.key, type: 'button', title: item.label, 'aria-label': item.label,
          'aria-pressed': (!icon || icon.kind === 'preset') && preset === item,
          onClick: () => apply({ kind: 'preset', key: item.key }) }, item.render(18))))
      : tab === 'image' ? h('button', { type: 'button', disabled: loading, className: 'heron-ai-icon-drop' + (over ? ' is-over' : ''),
        onClick: () => fileInput.current.click(),
        onDragOver: event => { event.preventDefault(); setOver(true) }, onDragLeave: () => setOver(false),
        onDrop: event => { event.preventDefault(); setOver(false); pickFile(event.dataTransfer.files[0]) } },
        h('span', null, '点击上传，或把图片拖到这里'), h('small', null, 'PNG / SVG / ICO / JPG，自动缩放为 64×64'),
        h('input', { ref: fileInput, type: 'file', hidden: true, accept: 'image/*',
          onChange: event => { pickFile(event.target.files[0]); event.target.value = '' } }))
      : tab === 'emoji' ? h('div', { className: 'heron-ai-icon-emojis' }, ICON_EMOJIS.map(emoji =>
        h('button', { key: emoji, type: 'button', 'aria-pressed': icon?.kind === 'emoji' && icon.emoji === emoji,
          onClick: () => apply(emojiDecoration(emoji)) }, emoji)))
      : h('div', { className: 'heron-ai-icon-text' },
        h('input', { value: text, maxLength: 4, 'aria-label': '图标文字', placeholder: '字',
          onChange: event => { setText(event.target.value); applyText(event.target.value, color) } }),
        h('div', { className: 'heron-ai-icon-colors' }, ICON_COLORS.map(value => h('button', { key: value, type: 'button',
          'aria-label': value, 'aria-pressed': value === color, style: { background: value },
          onClick: () => { setColor(value); applyText(text, value) } }))),
        h('small', null, '最多 2 个字符')),
      error ? h('p', { className: 'heron-ai-project-error', role: 'alert' }, error) : null,
      h('footer', null,
        h('button', { type: 'button', className: 'heron-ai-project-cancel', disabled: loading, onClick: () => apply(undefined) }, '恢复默认'),
        h('span', { className: 'heron-ai-project-footer-spacer' }),
        h('button', { type: 'button', className: 'heron-ai-project-save', disabled: loading || !!error, onClick: () => close({ icon: icon ?? null }) }, '完成')))
  }
  function IconEditorOverlay() {
    const editor = React.useSyncExternalStore(subscribe, iconEditorSnapshot)
    return editor ? h(IconEditor, { key: editor.target ? decorationKey(editor.target) : editor.heading, editor }) : null
  }

  function WorkspaceStatus() {
    const message = React.useSyncExternalStore(subscribe, () => error)
    return message ? h('button', { type: 'button', className: 'heron-ai-workspace-sync-error', title: message,
      onClick: () => { writes = writes.then(load).then(publish) } }, '工作区同步失败 · 重试') : null
  }
  ctx.slots.inject('shell.overlay', () => ctx.slots.register({ name: 'shell.overlay', id: 'heron-ai-workspace-icon-editor' }, IconEditorOverlay))
  ctx.slots.inject('sidebar.footer.action', () => ctx.slots.register({ name: 'sidebar.footer.action', id: 'heron-ai-workspace-status' }, WorkspaceStatus))
  ctx.effect(() => {
    const tag = document.createElement('style')
    tag.textContent = `
.heron-ai-workspace-sync-error{border:0;background:transparent;color:var(--dsw-alias-label-secondary);font:inherit;font-size:12px;padding:8px;cursor:pointer}
.heron-ai-project-close{display:flex;padding:4px;color:var(--dsw-alias-label-secondary)!important;border-radius:6px}
.heron-ai-project-close:hover{background:var(--dsw-alias-bg-layer-3)}
.heron-ai-project-footer-spacer{flex:1}
.heron-ai-project-cancel{color:var(--dsw-alias-label-secondary)!important;padding-inline:10px!important}
.heron-ai-project-save{background:var(--dsw-alias-label-primary)!important;color:var(--dsw-alias-bg-base)!important;min-width:72px}
.heron-ai-project-error{font-size:13px;color:#fa6c64;margin:12px 0 0;overflow-wrap:anywhere}
.heron-ai-icon-editor{box-sizing:border-box;width:min(340px,calc(100vw - 32px));margin:auto;border:1px solid var(--dsw-alias-border-l4);border-radius:16px;padding:16px;background:var(--dsw-alias-bg-layer-2);color:var(--dsw-alias-label-primary);font:inherit;box-shadow:0 20px 70px #0003}
.heron-ai-icon-editor::backdrop{background:#0005}
.heron-ai-icon-editor *{box-sizing:border-box}
.heron-ai-icon-editor button,.heron-ai-icon-editor input{font:inherit;color:inherit}
.heron-ai-icon-editor button{cursor:pointer;border:0;background:none}
.heron-ai-icon-editor header{display:flex;align-items:center;gap:12px;margin-bottom:14px}
.heron-ai-icon-editor header>div{flex:1;min-width:0}
.heron-ai-icon-editor h2{margin:0;font-size:15px;font-weight:650}
.heron-ai-icon-editor header p{margin:2px 0 0;font-size:12px;color:var(--dsw-alias-label-tertiary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.heron-ai-icon-preview{display:grid;place-items:center;width:44px;height:44px;flex:none;border-radius:12px;background:var(--dsw-alias-bg-layer-3);color:var(--dsw-alias-label-secondary)}
.heron-ai-icon-preview img{width:30px;height:30px;object-fit:contain}
.heron-ai-icon-tabs{display:flex;gap:4px;padding:3px;border-radius:10px;background:var(--dsw-alias-bg-layer-1, #0002);margin-bottom:12px}
.heron-ai-icon-tabs button{flex:1;height:28px;border-radius:7px!important;font-size:13px!important;color:var(--dsw-alias-label-secondary)!important}
.heron-ai-icon-tabs button[aria-selected=true]{background:var(--dsw-alias-bg-layer-3)!important;color:var(--dsw-alias-label-primary)!important}
.heron-ai-icon-drop{display:flex!important;flex-direction:column;align-items:center;justify-content:center;gap:4px;width:100%;height:96px;border:1px dashed var(--dsw-alias-border-l4)!important;border-radius:12px!important;font-size:13px!important;color:var(--dsw-alias-label-secondary)!important}
.heron-ai-icon-drop small{font-size:11px;color:var(--dsw-alias-label-tertiary)}
.heron-ai-icon-drop:hover,.heron-ai-icon-drop.is-over{border-color:var(--dsw-alias-state-business-primary)!important;color:var(--dsw-alias-label-primary)!important}
.heron-ai-icon-emojis{display:grid;grid-template-columns:repeat(8,1fr);gap:4px}
.heron-ai-icon-emojis button{height:34px;border-radius:8px!important;font-size:18px!important;background:var(--dsw-alias-bg-layer-3)!important}
.heron-ai-icon-emojis button[aria-pressed=true]{outline:2px solid var(--dsw-alias-state-business-primary);outline-offset:-2px}
.heron-ai-icon-text{display:flex;flex-wrap:wrap;align-items:center;gap:10px}
.heron-ai-icon-text input{width:64px;height:34px;border:1px solid var(--dsw-alias-border-l4);border-radius:8px;background:none;text-align:center;font-size:16px;outline:0}
.heron-ai-icon-text input:focus{border-color:var(--dsw-alias-label-secondary)}
.heron-ai-icon-text small{width:100%;font-size:11px;color:var(--dsw-alias-label-tertiary)}
.heron-ai-icon-colors{display:flex;gap:6px}
.heron-ai-icon-colors button{width:22px;height:22px;border-radius:6px!important}
.heron-ai-icon-colors button[aria-pressed=true]{outline:2px solid var(--dsw-alias-label-primary);outline-offset:1px}
.heron-ai-icon-editor footer{display:flex;align-items:center;gap:8px;margin-top:16px}
.heron-ai-icon-editor footer button{border-radius:10px;padding:5px 14px;font-size:13px}
`
    document.head.appendChild(tag)
    return () => tag.remove()
  })
}
