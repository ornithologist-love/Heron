import type { ReactNode } from 'react'
import type { ProviderIconConfig } from '../onboarding-config.ts'
import styles from './ModelsSection.module.css'

/**
 * One deployment-supplied provider mark. A monochrome icon is painted through
 * a mask filled with the current text color, so it follows the theme; any
 * other icon renders as its own image.
 * @param props.icon - the configured image source, mask mode, and scale.
 * @returns the icon element.
 */
export function ProviderIcon({ icon, size = 16 }: { icon: ProviderIconConfig; size?: number }): ReactNode {
  const url = `url("${icon.src}")`
  const transform = icon.scale === undefined ? undefined : `scale(${icon.scale})`
  if (icon.monochrome === true) {
    return (
      <span
        aria-hidden
        className={styles['providerIcon']}
        style={{
          width: size, height: size,
          background: 'currentColor',
          maskImage: url,
          WebkitMaskImage: url,
          maskSize: 'contain',
          WebkitMaskSize: 'contain',
          maskRepeat: 'no-repeat',
          WebkitMaskRepeat: 'no-repeat',
          maskPosition: 'center',
          WebkitMaskPosition: 'center',
          ...transform === undefined ? {} : { transform },
        }}
      />
    )
  }
  return (
    <img
      className={styles['providerIcon']}
      src={icon.src}
      alt=""
      aria-hidden
      style={{ width: size, height: size, transform }}
    />
  )
}
