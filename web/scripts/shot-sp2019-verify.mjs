/**
 * SP2019 农场归档闭环的关键点截图（预览页 + 归档中心搜索）。
 *
 * 用法：node scripts/shot-sp2019-verify.mjs
 * 输出：output/sp2019-verify/*.png
 */
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const base = process.env.UI_URL || 'http://192.0.2.3:5000'
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'sp2019-verify')
fs.mkdirSync(outDir, { recursive: true })

const only = process.env.ONLY || ''
const shots = [
  {
    name: '01-preview-small-docx',
    url: `${base}/#/preview/ARC-20260922-c57b57eaff`,
    wait: 9000,
    note: '5MB 真 docx：浏览器内 WASM 分页只读预览'
  },
  {
    name: '02-preview-xlsx',
    url: `${base}/#/preview/ARC-20260922-181162e599`,
    wait: 9000,
    note: '6.5MB 真 xlsx：多工作表只读预览'
  },
  {
    name: '03-preview-large-docx-52mb',
    url: `${base}/#/preview/ARC-20260922-f61089414a`,
    wait: 30000,
    note: '52MB 真 docx：交独立 DocPreview 服务（LibreOffice）渲染'
  },
  {
    name: '04-preview-broken-docx',
    url: `${base}/#/preview/ARC-20260922-0c1765e654`,
    wait: 9000,
    note: '损坏 docx（随机字节冒充）：判定不可预览 → 提供下载'
  }
].filter(s => !only || s.name.includes(only))

const browser = await chromium.launch()
const ctx = await browser.newContext({ viewport: { width: 1600, height: 1000 }, ignoreHTTPSErrors: true })
const report = []
for (const s of shots) {
  const page = await ctx.newPage()
  const errors = []
  page.on('pageerror', e => errors.push('pageerror: ' + e.message))
  page.on('console', m => { if (m.type() === 'error') errors.push('console: ' + m.text().slice(0, 200)) })
  try {
    await page.goto(s.url, { waitUntil: 'domcontentloaded', timeout: 60000 })
    await page.waitForTimeout(s.wait)
    const file = path.join(outDir, `${s.name}.png`)
    await page.screenshot({ path: file, fullPage: false })
    const bodyText = (await page.innerText('body')).replace(/\s+/g, ' ').slice(0, 300)
    report.push({ name: s.name, note: s.note, file, text: bodyText, errors })
  } catch (e) {
    report.push({ name: s.name, note: s.note, error: String(e).slice(0, 300) })
  } finally {
    await page.close()
  }
}

// 归档中心：按文件名搜索，验证"用户在管理中心能找到这个归档项"
if (!only || only.includes('center')) {
  const page = await ctx.newPage()
  const errors = []
  page.on('pageerror', e => errors.push('pageerror: ' + e.message))
  try {
    await page.goto(`${base}/#/archive`, { waitUntil: 'domcontentloaded', timeout: 60000 })
    await page.waitForTimeout(4000)
    // 归档项在自己的页签里：先切到"归档项"页签，再填搜索框
    const tab = page.getByRole('tab', { name: /归档项/ }).first()
    if (await tab.count()) { try { await tab.click({ timeout: 5000 }) } catch { } }
    await page.waitForTimeout(1500)
    const input = page.getByPlaceholder('搜索文件名 / 原始路径 / 归档 ID / SHA256').first()
    await input.click({ timeout: 10000 })
    await input.fill('real-word-large.docx')
    await page.waitForTimeout(4500)
    const file = path.join(outDir, '05-archive-center-search.png')
    await page.screenshot({ path: file, fullPage: false })
    report.push({ name: '05-archive-center-search', note: '归档中心按文件名搜索 real-word-large.docx', file, errors })
  } catch (e) {
    report.push({ name: '05-archive-center-search', error: String(e).slice(0, 300) })
  } finally {
    await page.close()
  }
}

await browser.close()
console.log(JSON.stringify(report, null, 2))
