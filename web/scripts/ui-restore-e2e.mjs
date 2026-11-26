/**
 * 用户视角的"还原门户"闭环：打开 /#/restore?archiveId=… → 点"还原到原位置" → 等真实完成 → 前后截图。
 *
 * 为什么单列：API 直调只证明后端能还原，用户在**页面上**点完能不能成、页面有没有如实反馈，
 * 必须用真浏览器跑一遍（历史上踩过"页面显示成功、其实中心在本地模拟目录还原"的坑）。
 *
 * 用法：UI_URL=http://192.0.2.3:5000 ARCHIVE_ID=ARC-... node scripts/ui-restore-e2e.mjs
 * 输出：output/sp2019-verify/restore-*.png + JSON 结论
 */
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const base = process.env.UI_URL || 'http://192.0.2.3:5000'
const archiveId = process.env.ARCHIVE_ID
if (!archiveId) { console.error('缺少 ARCHIVE_ID'); process.exit(2) }
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'sp2019-verify')
fs.mkdirSync(outDir, { recursive: true })

const browser = await chromium.launch()
const page = await browser.newPage({ viewport: { width: 1500, height: 950 } })
const errors = []
page.on('pageerror', e => errors.push('pageerror: ' + String(e).slice(0, 200)))
page.on('console', m => { if (m.type() === 'error') errors.push('console: ' + m.text().slice(0, 200)) })

const result = { archiveId, steps: [] }
await page.goto(`${base}/#/restore?archiveId=${encodeURIComponent(archiveId)}`, { waitUntil: 'domcontentloaded', timeout: 60000 })
await page.waitForTimeout(4000)
await page.screenshot({ path: path.join(outDir, 'restore-01-before.png') })
result.steps.push({ step: '打开还原页', text: (await page.innerText('body')).replace(/\s+/g, ' ').slice(0, 300) })

const btn = page.getByRole('button', { name: /还原到原位置|还原/ }).first()
if (await btn.count()) {
  await btn.click()
  result.steps.push({ step: '点击还原按钮', ok: true })
} else {
  result.steps.push({ step: '点击还原按钮', ok: false, note: '未找到按钮（可能该归档项状态不允许还原）' })
}

let settled = null
for (let i = 0; i < 24; i++) {
  await page.waitForTimeout(5000)
  const t = (await page.innerText('body')).replace(/\s+/g, ' ')
  if (/已还原到|还原失败|已还原|失败/.test(t)) { settled = t; break }
}
await page.screenshot({ path: path.join(outDir, 'restore-02-after.png') })
result.steps.push({ step: '等待结果', settledText: (settled || (await page.innerText('body')).replace(/\s+/g, ' ')).slice(0, 400) })
result.consoleErrors = errors
await browser.close()
console.log(JSON.stringify(result, null, 2))
