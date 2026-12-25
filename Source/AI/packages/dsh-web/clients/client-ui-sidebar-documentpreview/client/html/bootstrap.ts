/** Only the decoded document and its packaged assets cross into the iframe. */
import { decodeText } from './bytes.ts'

/** One statically declared local script or stylesheet, already read under the source file's authority. */
export interface HtmlAsset {
  readonly kind: 'script' | 'stylesheet'
  /** Original HTML attribute, not a Host absolute path. */
  readonly reference: string
  readonly data: Uint8Array<ArrayBuffer>
}

/** Complete bytes for one document; dependencies are finite and never requested by iframe messages. */
export interface HtmlBundle {
  readonly data: Uint8Array<ArrayBuffer>
  readonly assets: readonly HtmlAsset[]
}

export interface HtmlPayload {
  readonly html: string
  readonly assets: readonly { kind: HtmlAsset['kind']; reference: string; text: string }[]
}

export function createHtmlPayload(bundle: HtmlBundle): HtmlPayload {
  return {
    html: decodeText(bundle.data),
    assets: bundle.assets.map(asset => ({ kind: asset.kind, reference: asset.reference, text: decodeText(asset.data) })),
  }
}
