/**
 * 逐张核验截图"到底有没有画出内容"（像素级），避免只看文件名不看图。
 *
 * 用法：node verify-shots.mjs <截图根目录> [报告输出路径]
 *
 * 判定方法（在真实浏览器里解码 PNG → canvas → 采样统计）：
 *   · ink  = 与"主色背景"差异明显的像素占比
 *   · 结果分档：实质内容 / 轻内容（卡片·进度·横幅）/ 基本空白
 * 输出：控制台表格 + JSON（可用 DOCPREVIEW_VERIFY_JSON 指定路径）
 */
import { createRequire } from 'node:module'
import fs from 'node:fs'
import path from 'node:path'

const require = createRequire(import.meta.url)
const repo = path.resolve(new URL('.', import.meta.url).pathname.slice(1), '..', '..', '..')
const puppeteer = require(path.join(repo, 'tools', 'shot', 'node_modules', 'puppeteer'))

const DIR = process.argv[2]
if (!DIR) { console.error('用法：node verify-shots.mjs <截图目录>'); process.exit(2) }
const JSON_OUT = process.env.DOCPREVIEW_VERIFY_JSON || path.join(repo, 'output', 'shots-verify.json')

const files = []
for (const sc of fs.readdirSync(DIR, { withFileTypes: true }).filter((d) => d.isDirectory()).sort((a, b) => a.name.localeCompare(b.name))) {
  for (const f of fs.readdirSync(path.join(DIR, sc.name)).filter((f) => f.endsWith('.png')).sort()) {
    files.push({ scenario: sc.name, file: f, full: path.join(DIR, sc.name, f) })
  }
}

const browser = await puppeteer.launch({
  executablePath: 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  args: ['--no-sandbox'],
  defaultViewport: { width: 1600, height: 1000 }
})
const page = await browser.newPage()
await page.goto('about:blank')

const rows = []
for (const item of files) {
  const b64 = fs.readFileSync(item.full).toString('base64')
  const stat = await page.evaluate(async (b64) => {
    const img = new Image()
    img.src = 'data:image/png;base64,' + b64
    await img.decode()
    const canvas = document.createElement('canvas')
    canvas.width = img.naturalWidth
    canvas.height = img.naturalHeight
    const ctx = canvas.getContext('2d', { willReadFrequently: true })
    ctx.drawImage(img, 0, 0)
    const { data } = ctx.getImageData(0, 0, canvas.width, canvas.height)

    // 1) 找主色：每通道量化到 5bit（0..31）后取众数，再乘回 8bit（0..248）
    const buckets = new Map()
    let sampled = 0
    for (let i = 0; i < data.length; i += 4 * 7) {
      const key = ((data[i] >> 3) << 10) | ((data[i + 1] >> 3) << 5) | (data[i + 2] >> 3)
      buckets.set(key, (buckets.get(key) || 0) + 1)
      sampled++
    }
    let modal = 0, modalCount = 0
    for (const [k, v] of buckets) if (v > modalCount) { modal = k; modalCount = v }
    const mr = ((modal >> 10) & 31) << 3, mg = ((modal >> 5) & 31) << 3, mb = (modal & 31) << 3
    const bgShare = modalCount / sampled

    // 2) 统计与主色差异明显的像素
    let ink = 0, total = 0
    for (let i = 0; i < data.length; i += 4 * 3) {
      const dr = Math.abs(data[i] - mr), dg = Math.abs(data[i + 1] - mg), db = Math.abs(data[i + 2] - mb)
      if (dr + dg + db > 42) ink++     // 平均每通道差 > 14 才算"画了东西"
      total++
    }
    return { w: canvas.width, h: canvas.height, inkRatio: ink / total, bg: `rgb(${mr},${mg},${mb})`, bgShare: Number(bgShare.toFixed(3)) }
  }, b64)

  const pct = stat.inkRatio * 100
  const grade = pct >= 1 ? '实质内容' : pct >= 0.15 ? '轻内容(卡片/横幅/进度)' : '基本空白'
  rows.push({ ...item, ...stat, inkPct: Number(pct.toFixed(3)), grade })
}

await browser.close()

const width = Math.max(...rows.map((r) => r.scenario.length))
console.log('场景'.padEnd(width) + '  截图                              画布        ink%    判定')
for (const r of rows) {
  console.log(
    r.scenario.padEnd(width) + '  ' + r.file.padEnd(32) + '  ' +
    `${r.w}x${r.h}`.padEnd(11) + '  ' + String(r.inkPct).padStart(6) + '  ' + r.grade
  )
}

const blanks = rows.filter((r) => r.grade === '基本空白')
const light = rows.filter((r) => r.grade !== '实质内容')
console.log(`\n合计 ${rows.length} 张：实质内容 ${rows.length - light.length}，轻内容 ${light.length - blanks.length}，基本空白 ${blanks.length}`)
if (blanks.length) console.log('基本空白的截图：\n  ' + blanks.map((b) => `${b.scenario}/${b.file}`).join('\n  '))

fs.mkdirSync(path.dirname(JSON_OUT), { recursive: true })
fs.writeFileSync(JSON_OUT, JSON.stringify({ at: new Date().toISOString(), dir: DIR, rows }, null, 2))
console.log('明细 → ' + JSON_OUT)
