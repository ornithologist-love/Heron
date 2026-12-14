import { useEffect, useState } from 'react'
import { ImagePreview } from '../../../../shell-src/ui-primitives/ImagePreview.tsx'
import { fileBlob } from '../api.ts'
import { isZh } from '../locales.ts'
import { IconCodeOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import { LazyTextEditor } from '../lazy-text-editor.tsx'
import { t } from '../locales.ts'
import type { FileViewerDescriptor } from '../service.ts'

/** Docking supplies a shared editor for text files. Plugins can register specialized text presentations. */
function ImageFile({ data, path }: { data: Blob; path: string }) {
  const [url, setUrl] = useState('')
  useEffect(() => {
    const next = URL.createObjectURL(data)
    setUrl(next)
    return () => URL.revokeObjectURL(next)
  }, [data])
  return url && <ImagePreview src={url} alt={path} loadingLabel={t('loading')}
    failedLabel={isZh() ? '无法显示这张图片' : 'Cannot display image'} />
}

export function builtinViewers(): readonly FileViewerDescriptor[] {
  return [
    {
      id: 'image',
      title: () => isZh() ? '图片' : 'Image',
      exts: ['png', 'jpg', 'jpeg', 'gif', 'webp', 'bmp', 'ico', 'avif'],
      fetchStrategy: 'custom',
      load: (path, scope, signal) => fileBlob(scope, path, signal),
      component: props => <ImageFile data={props.customData as Blob} path={props.path} />,
    },
    {
      id: 'code',
      title: () => t('viewerCode'),
      icon: (size: number) => <IconCodeOutlineRegular size={size} />,
      exts: [],
      priority: -100,
      fetchStrategy: 'fsRead',
      // Declarative settings: ONE switch for the whole uncommitted-change
      // gutter (line tint + left bar + hover blame). Deliberately no
      // per-part switches.
      settings: {
        toggles: [{
          key: 'editorGitGutter',
          title: () => t('settingsEditorGitGutterTitle'),
          desc: () => t('settingsEditorGitGutterDesc'),
        }],
      },
      component: (props) => <LazyTextEditor {...props} />,
    },
  ]
}
