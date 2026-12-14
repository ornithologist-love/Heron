/**
 * The read-only paged preview for a file above the editable threshold.
 *
 * Source is shown as numbered text lines with horizontal scrolling.
 *
 * Scrolling is APPEND-ONLY, like VS Code's output/log view: reaching the bottom
 * pulls the next window and keeps everything already read on screen. There is
 * also an explicit "load all" in the notice bar, for a reader who wants the
 * whole thing up front rather than scroll-hunting for it.
 *
 * The one thing VS Code does not need and this does: a ROW CAP. Its `TextModel`
 * and its view are virtualized, so it can append a gigabyte into the model and
 * still keep the DOM small; this renders real elements. {@link MAX_PREVIEW_ROWS}
 * is therefore where appending stops and the reader is pointed at the download —
 * a visible ceiling beats a frozen tab, and it sits far above any log a person
 * reads in a side panel.
 *
 * Nothing here fetches the document: the file is above the editor's limit
 * precisely because holding it whole is what we are avoiding.
 */
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode, type UIEvent } from 'react'
import { IconRefreshOutlineRegular } from '@deepseek-ai/dsh-client-ui-primitives'
import type { SessionScope } from './api.ts'
import { saveFile } from './api.ts'
import { formatByteSize, MAX_EDITABLE_LABEL, type EditLimitReason } from '../editor-limits.ts'
import { splitLines, useTextPager } from './text-pages.ts'
import { t } from './locales.ts'
import css from './sidebar.module.css'

/**
 * How many rows the preview will append before it stops and points at the
 * download instead.
 *
 * This is a DOM budget, not a byte budget: the rows are real elements, and one
 * page of short JSONL lines is a few thousand of them. 50k keeps the worst case
 * (a JSONL log read end to end) at a couple of seconds of layout while still
 * covering any file a person reads in a side panel — the 6 MB reference log
 * lands around 35k records, comfortably inside it.
 */
export const MAX_PREVIEW_ROWS = 50_000

/** Distance from the bottom (px) at which the next page is pulled. */
const APPEND_THRESHOLD_PX = 320

/**
 * The read-only preview of one over-limit file.
 *
 * @param props.scope - the session scope.
 * @param props.path - the file being previewed.
 * @param props.size - the file's size in bytes (from the read that refused it).
 * @param props.reason - why the file stayed out of the edit buffer: the byte
 *   limit (`size`, also the fallback when absent) or the long-line probe
 *   (`line`, #1165). The notice names the actual limit.
 * @param props.visible - whether the tab is on screen; a parked tab stops reading.
 * @param props.revision - bumped by the host's refresh to restart from page one.
 * @param props.maxRows - row ceiling (defaults to {@link MAX_PREVIEW_ROWS}).
 * @returns the preview.
 */
export function LargeFileView(props: {
  scope: SessionScope
  path: string
  size: number
  reason?: EditLimitReason
  visible: boolean
  revision: number
  maxRows?: number
}): ReactNode {
  const { scope, path, size, visible, revision } = props
  const [downloadError, setDownloadError] = useState<string | null>(null)
  const maxRows = props.maxRows ?? MAX_PREVIEW_ROWS
  // The row ceiling is the HOOK's argument, not something this component
  // enforces from its own rendered row count: while `loadAll` walks pages, a
  // render-fresh count lags by however many pages React has not flushed.
  const pager = useTextPager(scope, path, visible, revision, maxRows)
  const bodyRef = useRef<HTMLDivElement | null>(null)

  const rows = useMemo(() => pager.pages.map(splitLines), [pager.pages])
  const totalRows = useMemo(() => rows.reduce((sum, page) => sum + page.length, 0), [rows])

  /** Pull the next page unless there is nothing left to pull. */
  const maybeLoadMore = useCallback((): void => {
    if (pager.atEnd || pager.atCap || pager.loadingAll) return
    pager.loadMore()
  }, [pager])

  // Fill the viewport: a page that does not reach the bottom leaves nothing to
  // scroll, so the scroll handler would never fire and the reader would sit in
  // front of a half-empty pane. Re-checking after each append makes a short file
  // load in as many pages as it takes to overflow — and stop at EOF.
  useEffect(() => {
    const el = bodyRef.current
    if (el === null || !visible) return
    if (el.scrollHeight <= el.clientHeight + 8) maybeLoadMore()
  }, [visible, pager.pages.length, pager.atEnd, pager.atCap, maybeLoadMore])

  const onScroll = (event: UIEvent<HTMLDivElement>): void => {
    const el = event.currentTarget
    if (el.scrollHeight - el.scrollTop - el.clientHeight <= APPEND_THRESHOLD_PX) maybeLoadMore()
  }

  const firstNumber = pager.lineStarts[0] ?? 1
  const lastNumber = Math.max(firstNumber, firstNumber + totalRows - 1)
  /** The footer only means something while there is more to come, or once more
   *  than one window has arrived (a single-page file needs no commentary). */
  const showFooter = !pager.atEnd || pager.pages.length > 1

  return (
    <div className={css.largeFile}>
      <div className={css.largeFileNotice}>
        <span>{props.reason === 'line'
          ? t('previewLongLineNotice', { size: formatByteSize(size) })
          : t('previewOnlyNotice', { size: formatByteSize(size), limit: MAX_EDITABLE_LABEL })}</span>
        <button
          type="button"
          className={css.largeFileNoticeAction}
          disabled={pager.atEnd || pager.atCap || pager.loadingAll}
          title={pager.atCap ? t('previewRowLimit', { rows: maxRows }) : undefined}
          onClick={pager.loadAll}
        >
          {pager.loadingAll
            ? t('loadAllProgress', {
              loaded: formatByteSize(pager.loadedBytes),
              total: formatByteSize(size),
            })
            : t('loadAll')}
        </button>
        <button type="button" className={css.largeFileDownload} onClick={() => {
          setDownloadError(null)
          void saveFile(scope, path).catch(error => setDownloadError(String(error)))
        }}>
          {t('downloadToView')}
        </button>
      </div>
      {pager.atCap && (
        <div className={css.editorBanner}>{t('previewRowLimit', { rows: maxRows })}</div>
      )}
      <div
        className={css.largeFileBody}
        ref={bodyRef}
        onScroll={onScroll}
      >
        {downloadError !== null && <div className={css.editorError}>{downloadError}</div>}
        {pager.error !== null && <div className={css.editorError}>{pager.error}</div>}
        {pager.error === null && pager.loading && pager.pages.length === 0 && (
          <div className={css.editorPlaceholder}>{t('loading')}</div>
        )}
        {pager.error === null && pager.pages.length > 0 && (
          <div className={css.largeFileLines}>
            {rows.flatMap((lines, pageIndex) => {
              const start = pager.lineStarts[pageIndex] ?? 1
              return lines.map((line, rowIndex) => (
                <div className={css.largeFileLine} key={`${pageIndex}:${rowIndex}`}>
                  <span className={css.largeFileLineNo} aria-hidden="true">{start + rowIndex}</span>
                  <span className={css.largeFileLineText}>{line === '' ? '\u00a0' : line}</span>
                </div>
              ))
            })}
          </div>
        )}
        {pager.error === null && pager.atEnd && totalRows === 0 && !pager.loading && (
          <div className={css.editorPlaceholder}>{t('largeFileEmpty')}</div>
        )}
      </div>
      {showFooter && (
        <div className={css.largeFilePager}>
          <span className={css.largeFilePageLabel}>
            {t('pagedLineRange', { from: firstNumber, to: lastNumber })}
            {' · '}
            {`${formatByteSize(pager.loadedBytes)} / ${formatByteSize(size)}`}
          </span>
          {pager.loading && !pager.loadingAll && <span className={css.largeFilePageLabel}>{t('loading')}</span>}
          <button
            type="button"
            className={css.iconButton}
            aria-label={t('refresh')}
            title={t('refresh')}
            onClick={pager.reload}
          >
            <IconRefreshOutlineRegular size={14} />
          </button>
        </div>
      )}
    </div>
  )
}
