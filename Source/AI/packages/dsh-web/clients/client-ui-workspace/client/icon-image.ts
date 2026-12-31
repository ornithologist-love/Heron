export const ICON_SIZE = 64

/** Keep just one square PNG thumbnail for both the Web and native sidebars. */
export function renderIcon(draw: (g: CanvasRenderingContext2D) => void) {
  const canvas = document.createElement('canvas')
  canvas.width = canvas.height = ICON_SIZE
  draw(canvas.getContext('2d')!)
  return canvas.toDataURL('image/png')
}

export async function imageIcon(file: Blob, messages: { invalid: string; size: string; decode: string }) {
  if (!file?.type.startsWith('image/')) throw Error(messages.invalid)
  if (file.size > 4 * 1024 * 1024) throw Error(messages.size)
  const url = URL.createObjectURL(file)
  try {
    const image = new Image()
    image.src = url
    await image.decode()
    if (!image.naturalWidth || !image.naturalHeight) throw Error(messages.decode)
    const scale = ICON_SIZE / Math.max(image.naturalWidth, image.naturalHeight)
    const width = image.naturalWidth * scale, height = image.naturalHeight * scale
    return renderIcon(g => {
      g.imageSmoothingQuality = 'high'
      g.drawImage(image, (ICON_SIZE - width) / 2, (ICON_SIZE - height) / 2, width, height)
    })
  } catch {
    throw Error(messages.decode)
  } finally {
    URL.revokeObjectURL(url)
  }
}
