// 损坏文件预览行为验证：逐个把 web/public/samples-broken/*.docx 交给预览引擎，记录成功/失败与错误类型。
// 用途：确认"需要 Office 修复才能打开的 Word"在我们自家预览里到底是渲染、报错还是可降级。
// 用法：cd web && node scripts/smoke-broken.mjs
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const root = path.resolve(import.meta.dirname, '..')
const dir = path.join(root, 'public', 'samples-broken')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'e2e')
fs.mkdirSync(outDir, { recursive: true })
const samples = fs.existsSync(dir)
  ? fs.readdirSync(dir).filter(f => f.endsWith('.docx')).sort()
  : []
if (!samples.length) { console.error('缺少损坏样本，先跑 scripts/make-broken-samples.py'); process.exit(1) }

const server = await createServer({ root, server: { port: 5199, strictPort: true, host: '127.0.0.1' } })
await server.listen()
const browser = await chromium.launch({ channel: 'msedge', headless: true })
const rows = []
try {
  for (const name of samples) {
    const ctx = await browser.newContext({ viewport: { width: 1000, height: 800 } })
    const page = await ctx.newPage()
    const url = `http://127.0.0.1:5199/smoke-large.html?fmt=docx&file=${encodeURIComponent('/samples-broken/' + name)}`
    let verdict = '未知'
    let line = ''
    try {
      await page.goto(url, { waitUntil: 'domcontentloaded' })
      await page.waitForFunction(() => (document.getElementById('log')?.textContent || '').includes('DONE=1'), null, { timeout: 120000 })
      line = await page.locator('#log').innerText()
      const err = (line.match(/^docx\.ERROR=(.*)$/m) || [])[1] || ''
      const ink = /docx\.canvasInk=true/.test(line)
      verdict = err ? (ink ? '部分渲染+报错' : '拒绝预览') : (ink ? '成功预览' : '无内容')
      const shot = path.join(outDir, `broken-${name.replace(/\.docx$/, '')}.png`)
      await page.screenshot({ path: shot, fullPage: true })
    } catch (e) {
      verdict = '超时/异常'
      line = String(e.message)
    } finally {
      await ctx.close()
    }
    const errMsg = (line.match(/^docx\.ERROR=(.*)$/m) || [])[1] || ''
    const ink = /docx\.canvasInk=true/.test(line)
    const loadMs = (line.match(/^docx\.load\.ms=(\d+)$/m) || [])[1] || ''
    const count = (line.match(/^docx\.count=(\d+)$/m) || [])[1] || ''
    rows.push({ name, verdict, ink: ink ? 'true' : 'false', loadMs, pages: count, error: errMsg })
    console.log(`${name.padEnd(34)} ${verdict.padEnd(10)} ink=${ink ? 'Y' : 'N'} load=${loadMs || '-'}ms pages=${count || '-'}`)
    if (errMsg) console.log(`    ERROR: ${errMsg}`)
  }
} finally {
  await browser.close()
  await server.close()
}
const txt = rows.map(r => `${r.name}\t${r.verdict}\tink=${r.ink}\tload=${r.loadMs}ms\tpages=${r.pages}\t${r.error}`).join('\n')
fs.writeFileSync(path.join(outDir, 'broken-samples-summary.txt'), txt, 'utf8')
console.log('\n=== 汇总 ===')
console.log(txt)
