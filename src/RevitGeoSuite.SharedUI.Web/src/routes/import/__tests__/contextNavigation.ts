import type { WebView } from '$lib/project/__tests__/webview'

type Flush = () => Promise<void>

/** Exercise the single-output paths in the original selection, terrain and coverage suites. */
export async function openSingleOutput(target: HTMLElement, flush: Flush) {
  const find = (label: RegExp) => Array.from(target.querySelectorAll('button')).find(b => label.test(b.textContent?.trim() ?? ''))!
  find(/^(Data|データ)$/).click()
  await flush()
  find(/^3D(?: context|コンテキスト)/).click()
  await flush()
}

export async function throughReview(target: HTMLElement, flush: Flush) {
  const review = Array.from(target.querySelectorAll('button')).find(b => /^(Review|確認)$/.test(b.textContent?.trim() ?? ''))
  review?.click()
  await flush()
}

export function answerStage(web: WebView, documentId: string | null, documentTitle: string) {
  web.reply(web.next('georeference.getCurrentState'), { documentId, documentTitle, storedCrsEpsgCode: 6677 })
  if (web.posted.at(-1)?.method === 'readiness.getStatus') {
    web.reply(web.next('readiness.getStatus'), { exportReadiness: { status: 'ready' } })
  }
}
