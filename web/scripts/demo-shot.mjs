// 给"本机预览演示"页截图（验证 + 交付证据）：依次选中若干样本，等 #meta 稳定后截图。
// 用法：先 start-demo.ps1，再 node scripts/demo-shot.mjs
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const base = process.env.DEMO_BASE || 'http://localhost:5177'
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'playwright', 'e2e')
fs.mkdirSync(outDir, { recursive: true })
const targets = (process.argv[2] || '/samples-repaired/repaired-broken-1-truncated-xml.docx,/samples-large/large-word.docx,/samples-large/large-ppt.pptx,/samples-large/large-doc.pdf').split(',')

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const page = await browser.newPage({ viewport: { width: 1280, height: 900 } })
await page.goto(base + '/preview-demo.html', { waitUntil: 'domcontentloaded' })
for (const value of targets) {
  const want = value.split('/').pop()
  await page.selectOption('#sel', value)
  // 关键：必须等"当前文件"真的加载完（只判断状态词会在上一个文件的状态上直接通过，曾截到旧内容）
  await page.waitForFunction((n) => {
    const t = document.getElementById('meta')?.textContent || ''
    return t.includes(n) && (t.includes('渲染成功') || t.includes('Range') || t.includes('工作表') || t.includes('失败') || t.includes('不支持'))
  }, want, { timeout: 180000 }).catch(() => {})
  await new Promise(r => setTimeout(r, 1500))
  const meta = await page.locator('#meta').innerText()
  const name = value.split('/').pop().replace(/\./g, '-')
  const file = path.join(outDir, `demo-${name}.png`)
  await page.screenshot({ path: file, fullPage: false })
  console.log(`[${value}]\n  ${meta.replace(/\n/g, '\n  ')}\n  saved ${file}`)
  // Word/PPT：再翻一页截图，验证翻页确实可用（用户反馈"没翻页"）
  if (/\.(docx|pptx)$/i.test(want)) {
    const navVisible = await page.locator('#nav').isVisible().catch(() => false)
    const pageBefore = await page.locator('#pageInfo').innerText().catch(() => '')
    await page.click('#btnNext').catch(() => {})
    await new Promise(r => setTimeout(r, 1200))
    const pageAfter = await page.locator('#pageInfo').innerText().catch(() => '')
    const file2 = path.join(outDir, `demo-${name}-p2.png`)
    await page.screenshot({ path: file2, fullPage: false })
    console.log(`  翻页控件可见=${navVisible}；页码 ${pageBefore} → ${pageAfter}；saved ${file2}`)
    // Word 额外验证"查找"（官方 ScrollViewer 的 findText/findNext）
    if (/\.docx$/i.test(want)) {
      await page.fill('#findText', '归档')
      await page.click('#btnFind')
      await new Promise(r => setTimeout(r, 1500))
      const hits = await page.locator('#findHits').innerText().catch(() => '')
      const file3 = path.join(outDir, `demo-${name}-find.png`)
      await page.screenshot({ path: file3, fullPage: false })
      console.log(`  查找"归档" → ${hits || '(无结果文本)'}；saved ${file3}`)
    }
  }
}
await browser.close()
