// 50MB 级大文件预览压测：每种格式用**独立页面**跑（避免互相影响），记录耗时/内存/是否渲染成功并截图。
// 用法：cd web && node scripts/smoke-large.mjs [docx,xlsx,pptx,pdf]
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const root = path.resolve(import.meta.dirname, '..')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'e2e')
fs.mkdirSync(outDir, { recursive: true })
const targets = (process.argv[2] || 'docx,xlsx,pptx,pdf').split(',').map(s => s.trim()).filter(Boolean)
const files = {
  docx: process.env.DOCX_FILE || '/samples-large/large-word.docx',
  xlsx: process.env.XLSX_FILE || '/samples-large/large-excel.xlsx',
  pptx: process.env.PPTX_FILE || '/samples-large/large-ppt.pptx',
  pdf: process.env.PDF_FILE || '/samples-large/large-doc.pdf'
}
for (const t of targets) {
  const p = path.join(root, 'public', files[t])
  if (!fs.existsSync(p)) { console.error(`缺少样本 ${p}，先跑 scripts/make-large-samples.py`); process.exit(1) }
}

const server = await createServer({ root, server: { port: 5199, strictPort: true, host: '127.0.0.1' } })
await server.listen()
console.log('vite dev ready on http://127.0.0.1:5199')

const browser = await chromium.launch({ channel: 'msedge', headless: true, args: ['--enable-precise-memory-info'] })
const summary = []
try {
  for (const fmt of targets) {
    const ctx = await browser.newContext({ viewport: { width: 1200, height: 900 } })
    const page = await ctx.newPage()
    page.on('pageerror', e => console.log(`[${fmt}][pageerror]`, e.message))
    page.on('console', m => { if (m.type() === 'error') console.log(`[${fmt}][console-error]`, m.text()) })
    console.log(`\n===== ${fmt} : ${files[fmt]} =====`)
    const t0 = Date.now()
    try {
      await page.goto(`http://127.0.0.1:5199/smoke-large.html?fmt=${fmt}&file=${encodeURIComponent(files[fmt])}`,
        { waitUntil: 'domcontentloaded' })
      await page.waitForFunction(() => (document.getElementById('log')?.textContent || '').includes('DONE=1'),
        null, { timeout: 300000 })
      const log = await page.locator('#log').innerText()
      console.log(log)
      summary.push(log)
      const shot = path.join(outDir, `ooxml-large-${fmt}.png`)
      await page.screenshot({ path: shot, fullPage: true })
      console.log('saved', shot, `（总耗时 ${((Date.now() - t0) / 1000).toFixed(1)}s）`)
      // 元素级截图：整页截图常常框不住 canvas（Excel 的 canvas 在滚动容器里），单独截画布更直观
      const canvas = page.locator('#stage canvas').first()
      if (await canvas.count()) {
        const elShot = path.join(outDir, `ooxml-large-${fmt}-canvas.png`)
        await canvas.screenshot({ path: elShot }).catch(() => {})
        console.log('saved', elShot)
      }
    } catch (e) {
      console.log(`[${fmt}] 压测失败/超时：${e.message}`)
      const log = await page.locator('#log').innerText().catch(() => '(无日志)')
      console.log(log)
      summary.push(`fmt=${fmt}\n${log}\nTIMEOUT=${e.message}`)
      await page.screenshot({ path: path.join(outDir, `ooxml-large-${fmt}-FAILED.png`), fullPage: true }).catch(() => {})
    } finally {
      await ctx.close()
    }
  }
} finally {
  await browser.close()
  await server.close()
}
fs.writeFileSync(path.join(outDir, 'ooxml-large-summary.txt'), summary.join('\n\n=====\n\n'), 'utf8')
console.log('\n===== 汇总已写入 output/playwright/e2e/ooxml-large-summary.txt =====')

