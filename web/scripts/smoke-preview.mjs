// 预览引擎（@silurus/ooxml / Rust+WASM）冒烟测试：起 Vite dev → 用本机 Edge 打开 web/smoke.html →
// 断言 docx/xlsx 都加载出 canvas 且画上了内容 → 截图。仅开发用，不参与生产构建。
//
// 用法：cd web && node scripts/smoke-preview.mjs
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const root = path.resolve(import.meta.dirname, '..')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'e2e')
fs.mkdirSync(outDir, { recursive: true })

const server = await createServer({ root, server: { port: 5199, strictPort: true, host: '127.0.0.1' } })
await server.listen()
console.log('vite dev ready on http://127.0.0.1:5199')

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const page = await browser.newPage({ viewport: { width: 900, height: 1200 } })
page.on('console', m => console.log('[console]', m.type(), m.text()))
page.on('pageerror', e => console.log('[pageerror]', e.message))
page.on('requestfailed', r => console.log('[requestfailed]', r.url(), r.failure()?.errorText))

try {
  await page.goto('http://127.0.0.1:5199/smoke.html', { waitUntil: 'domcontentloaded' })
  await page.waitForFunction(() => (document.getElementById('log')?.textContent || '').includes('SMOKE_DONE'), null, { timeout: 90000 })
  const log = await page.locator('#log').innerText()
  console.log('=== 冒烟结果 ===')
  console.log(log)
  const file = path.join(outDir, 'ooxml-smoke-预览引擎渲染.png')
  await page.screenshot({ path: file, fullPage: true })
  console.log('saved', file)
  const ok = /docx\.canvasInk=true/.test(log) && /xlsx\.canvasInk=true/.test(log) && !/ERROR/.test(log)
  console.log(ok ? 'SMOKE PASS' : 'SMOKE FAIL')
  process.exitCode = ok ? 0 : 2
} finally {
  await browser.close()
  await server.close()
}
