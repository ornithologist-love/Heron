import { useEffect, useState, type ComponentType } from 'react'
import type { Context } from '../../docking/context-types.ts'
import type { FileEditorPresentation, FileEditorSurfaceProps } from '../../docking/client/file-editor-presentation.ts'
import type { FileViewerDescriptor } from '../../docking/client/service.ts'

interface ClientModuleSystem {
  import(specifier: string): Promise<unknown>
}

type CrepeComponent = ComponentType<FileEditorSurfaceProps>
type CrepeFactory = (require: (spec: string) => unknown) => { CrepeEditor?: CrepeComponent }

const CREPE_GLOBAL = '__heronAiMarkdownCrepe__'
const CREPE_EXTERNALS = [
  'react',
  'react/jsx-runtime',
  'react-dom',
  'react-dom/client',
  '@deepseek-ai/dsh-client-ui-primitives',
] as const

let moduleSystem: ClientModuleSystem | undefined
let loadedCrepe: CrepeComponent | undefined
let inflight: Promise<CrepeComponent> | undefined

function chunkUrl(): string {
  const base = typeof document !== 'undefined' && document.baseURI ? document.baseURI : window.location.href
  return new URL('plugins/heron-ai-markdown-editor/crepe.js', base).href
}

function injectChunkScript(): Promise<void> {
  const registry = globalThis as Record<string, unknown>
  if (typeof registry[CREPE_GLOBAL] === 'function') return Promise.resolve()
  return new Promise<void>((resolve, reject) => {
    const script = document.createElement('script')
    script.src = chunkUrl()
    script.async = true
    script.onload = () => {
      script.remove()
      resolve()
    }
    script.onerror = () => {
      script.remove()
      reject(new Error('Failed to load Markdown editor chunk'))
    }
    document.head.appendChild(script)
  })
}

async function loadCrepeEditor(): Promise<CrepeComponent> {
  if (loadedCrepe !== undefined) return loadedCrepe
  if (inflight !== undefined) return inflight
  inflight = (async () => {
    const system = moduleSystem
    if (system === undefined) throw new Error('Client module system unavailable for Markdown editor')
    const [resolvedEntries] = await Promise.all([
      Promise.all(CREPE_EXTERNALS.map(async spec => [spec, await system.import(spec)] as const)),
      injectChunkScript(),
    ])
    const table = new Map<string, unknown>(resolvedEntries)
    const factory = (globalThis as Record<string, unknown>)[CREPE_GLOBAL] as CrepeFactory | undefined
    if (typeof factory !== 'function') throw new Error('Markdown editor chunk did not register factory')
    const exports = factory((spec) => {
      if (!table.has(spec)) throw new Error(`Markdown editor chunk requested unknown external: ${spec}`)
      return table.get(spec)
    })
    if (exports.CrepeEditor === undefined) throw new Error('Markdown editor chunk missing CrepeEditor export')
    loadedCrepe = exports.CrepeEditor
    return loadedCrepe
  })().catch((error: unknown) => {
    inflight = undefined
    throw error
  })
  return inflight
}

function LazyCrepeEditor(props: FileEditorSurfaceProps) {
  const [Editor, setEditor] = useState<CrepeComponent | undefined>(() => loadedCrepe)
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    if (Editor !== undefined) return
    let cancelled = false
    void loadCrepeEditor().then(
      component => { if (!cancelled) setEditor(() => component) },
      failure => { if (!cancelled) setError(failure instanceof Error ? failure.message : String(failure)) },
    )
    return () => { cancelled = true }
  }, [Editor])

  if (error !== null) {
    return <div style={{ padding: 16, fontSize: 13, color: 'var(--dsw-alias-state-error-primary)' }}>{error}</div>
  }
  if (Editor === undefined) {
    return <div style={{ padding: 16, fontSize: 13, color: 'var(--dsw-alias-label-tertiary)' }}>Loading Markdown editor…</div>
  }
  return <Editor {...props} />
}

export const markdownEditor: FileEditorPresentation = {
  language: codeMirror => codeMirror.markdownLanguage(),
  labels: t => ({ preview: t('changesHtmlRender'), edit: t('changesMdRaw') }),
  surface: props => <LazyCrepeEditor {...props} />,
}

export const markdownViewer: FileViewerDescriptor = {
  id: 'markdown',
  title: 'Markdown',
  icon: size => (
    <svg width={size} height={size} viewBox="0 0 16 16" fill="none" aria-hidden="true">
      <rect x="1.5" y="2.5" width="13" height="11" rx="2" stroke="currentColor" strokeWidth="1.5" />
      <path d="M4 10.5V5.5l2 2.5 2-2.5v5M9.5 10.5v-5l2 2.5 2-2.5v5" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  ),
  exts: ['md', 'markdown'],
  fetchStrategy: 'fsRead',
  textEditor: markdownEditor,
}

export const inject = ['betterSidebar', 'modules']

export function apply(ctx: Context & { modules?: ClientModuleSystem }): void {
  moduleSystem = ctx.modules
  ctx.effect(() => ctx.betterSidebar.registerFileViewer(markdownViewer))
}
