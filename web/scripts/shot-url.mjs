/** 通用单页截图：SHOT_URL=... SHOT_NAME=... node scripts/shot-url.mjs（用于临时取证，输出到 output/sp2019-verify/） */
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const url = process.env.SHOT_URL
const name = process.env.SHOT_NAME || 'shot'
const waitMs = Number(process.env.SHOT_WAIT || 12000)
if (!url) { console.error('缺少 SHOT_URL'); process.exit(2) }
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'sp2019-verify')
fs.mkdirSync(outDir, { recursive: true })

const browser = await chromium.launch()
const page = await browser.newPage({ viewport: { width: 1600, height: 1000 } })
const errors = []
page.on('pageerror', e => errors.push(String(e).slice(0, 200)))
page.on('console', m => { if (m.type() === 'error') errors.push(m.text().slice(0, 200)) })
await page.goto(url, { waitUntil: 'domcontentloaded', timeout: 60000 })
await page.waitForTimeout(waitMs)
const file = path.join(outDir, `${name}.png`)
await page.screenshot({ path: file })
console.log(JSON.stringify({ file, title: await page.title(), text: (await page.innerText('body')).replace(/\s+/g, ' ').slice(0, 260), errors }, null, 2))
await browser.close()
