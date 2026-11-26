/**
 * 用真实浏览器给 Viewer / Editor 截图（本机与真机共用）。
 *
 * 用法：node shots.mjs <base> <filesBase> <apiKey> [outDir]
 * 依赖：复用仓库 tools/shot/node_modules 里的 puppeteer，优先系统 Edge/Chrome。
 */
import { createRequire } from 'node:module'
import { mkdirSync, existsSync } from 'node:fs'
import path from 'node:path'

const require = createRequire(import.meta.url)
const repo = path.resolve(new URL('.', import.meta.url).pathname.slice(1), '..', '..', '..')
const puppeteer = require(path.join(repo, 'tools', 'shot', 'node_modules', 'puppeteer'))

const BASE = (process.argv[2] || 'http://127.0.0.1:5188').replace(/\/$/, '')
const FILES = (process.argv[3] || 'http://127.0.0.1:5199/files').replace(/\/$/, '')
const KEY = process.argv[4] || 'dev-key-change-me'
const OUT = process.argv[5] || path.join(repo, 'output', 'docpreview-test', 'shots')

const BROWSERS = [
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe'
]

const SHOTS = [
  { name: '01-word-viewer', file: 'report.docx', wait: '#host canvas' },
  { name: '02-excel-viewer', file: 'sheet.xlsx', wait: '#host canvas' },
  { name: '03-ppt-viewer', file: 'deck.pptx', wait: '#host canvas' },
  { name: '04-legacy-doc-converted', file: 'legacy.doc', wait: '#host canvas' },
  { name: '05-large-pdf', file: 'big.pdf', wait: 'iframe.dp-frame' },
  { name: '06-broken-repaired', file: 'broken-truncated.docx', wait: '#host canvas' },
  { name: '07-unreadable-download', file: 'broken-no-doc.docx', wait: '.dp-center-card' },
  { name: '08-text-fallback', file: 'fake.docx', wait: '.dp-text, .dp-center-card' }
]

async function createSession(body) {
  const response = await fetch(`${BASE}/api/sessions`, {
    method: 'POST',
    headers: { 'X-Api-Key': KEY, 'Content-Type': 'application/json' },
    body: JSON.stringify(body)
  })
  return response.json()
}

async function main() {
  mkdirSync(OUT, { recursive: true })
  const browser = await puppeteer.launch({
    ...(BROWSERS.find((p) => existsSync(p)) ? { executablePath: BROWSERS.find((p) => existsSync(p)) } : {}),
    args: ['--no-sandbox', '--disable-dev-shm-usage'],
    defaultViewport: { width: 1440, height: 900, deviceScaleFactor: 1 }
  })
  try {
    for (const shot of SHOTS) {
      const session = await createSession({ name: shot.file, readUrl: `${FILES}/${shot.file}`, user: 'CONTOSO\\svc-monitoring', mode: 'view' })
      if (!session.viewerUrl) { console.log(`[skip] ${shot.name}: ${JSON.stringify(session)}`); continue }
      const page = await browser.newPage()
      const started = Date.now()
      await page.goto(BASE + session.viewerUrl, { waitUntil: 'domcontentloaded', timeout: 120000 })
      try {
        await page.waitForSelector(shot.wait, { timeout: 120000 })
      } catch {
        await page.waitForSelector('.dp-center-card', { timeout: 30000 }).catch(() => { })
      }
      await new Promise((r) => setTimeout(r, 1800))   // 等首屏渲染稳定
      const file = path.join(OUT, shot.name + '.png')
      await page.screenshot({ path: file })
      console.log(`[shot] ${shot.name} → ${file}（${Date.now() - started}ms）`)
      await page.close()
    }

    // 编辑页
    const editSession = await createSession({
      name: 'report.docx', readUrl: `${FILES}/report.docx`, writeUrl: `${FILES}/report.docx`,
      user: 'CONTOSO\\svc-monitoring', mode: 'edit'
    })
    if (editSession.editorUrl) {
      const page = await browser.newPage()
      await page.goto(BASE + editSession.editorUrl, { waitUntil: 'domcontentloaded', timeout: 120000 })
      await page.waitForSelector('#saveText', { timeout: 30000 }).catch(() => { })
      await new Promise((r) => setTimeout(r, 9000))
      const file = path.join(OUT, '09-editor.png')
      await page.screenshot({ path: file })
      console.log(`[shot] 09-editor → ${file}`)
      await page.close()
    } else {
      console.log('[skip] 09-editor: ' + JSON.stringify(editSession))
    }
  } finally {
    await browser.close()
  }
}

main().catch((e) => { console.error(e); process.exit(1) })
