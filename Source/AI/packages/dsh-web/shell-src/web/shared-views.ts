import { createElement, forwardRef, type ElementType } from 'react'

/** Live bindings for the two shell-owned UI libraries. All clients keep the same
 * module namespace, React runtime, store and docking engine across a replacement. */
const primitives = '@deepseek-ai/dsh-client-ui-primitives'
const dockkit = '@deepseek-ai/dsh-client-ui-dockkit'
type Exports = Record<string, unknown>
interface Views {
  styles: string
  create(require: (id: string) => unknown): { primitives: Exports } & Exports
}

async function load(revision: string): Promise<Views> {
  if (!/^[0-9a-f]{16}$/.test(revision)) throw Error('Invalid view revision')
  // Use a classic script so the browser does not retain each full revision in its ESM cache.
  const script = document.createElement('script') as HTMLScriptElement & { views?: Views }
  script.src = './plugins/@heron-ai/shell-views/client.js?rev=' + revision
  try {
    await new Promise<void>((resolve, reject) => {
      script.onload = () => resolve()
      script.onerror = () => reject(Error('Could not load shared views'))
      document.head.append(script)
    })
    if (!script.views?.styles) throw Error('Missing shared view bundle')
    return script.views
  } finally { script.remove() }
}

export function bindSharedViews(modules: Exports) {
  const original = { [primitives]: modules[primitives] as Exports, [dockkit]: modules[dockkit] as Exports }
  let current = original
  for (const id of [primitives, dockkit] as const) {
    const namespace = Object.create(null)
    for (const [key, value] of Object.entries(original[id])) {
      const read = () => current[id][key]
      // A client can destructure a component once or cache a JSX element at module scope.
      // Give those elements a stable React type that resolves the implementation when rendered.
      // The form model and dock controller are stateful constructors, not views.
      const component = id === dockkit ? ['DockSurface', 'DockLayout', 'FloatLayer'].includes(key)
        : /^[A-Z]/.test(key) && key !== 'SettingsFormModel' &&
          (typeof value === 'function' || (value !== null && typeof value === 'object' && '$$typeof' in value))
      if (component) {
        const view = forwardRef((props, ref) => createElement(read() as ElementType, ref == null ? props : { ...props, ref }))
        view.displayName = key
        namespace[key] = view
      } else Object.defineProperty(namespace, key, { enumerable: true, get: read })
    }
    modules[id] = Object.freeze(namespace)
  }
  let activeStyle: HTMLStyleElement | undefined
  return async (revision: string) => {
    const bundle = await load(revision)
    const { primitives: components, ...surface } = bundle.create(id => {
      if (id === primitives) return original[primitives] // Document-wide input modality.
      if (!Object.hasOwn(modules, id)) throw Error('Unknown platform module ' + id)
      return modules[id]
    })
    const next = { [primitives]: components, [dockkit]: { ...original[dockkit], ...surface } }
    for (const key of Object.keys(original[primitives]))
      if (!Object.hasOwn(components, key)) throw Error('Missing UI export ' + key)
    const style = document.createElement('style')
    style.dataset.heronViews = revision
    style.textContent = bundle.styles
    return (mount: () => void) => {
      const previous = current
      const sheet = document.querySelector<HTMLLinkElement>('link[rel="stylesheet"][href*="assets/index-"]')
      const previousStyle = activeStyle ?? sheet
      if (previousStyle) previousStyle.disabled = true
      if (sheet) sheet.after(style)
      else document.head.append(style)
      current = next
      try { mount() }
      catch (error) {
        style.remove()
        if (previousStyle) previousStyle.disabled = false
        current = previous
        mount()
        throw error
      }
      activeStyle?.remove()
      activeStyle = style
    }
  }
}
