/**
 * 编辑 + 写回 端到端真实验证（浏览器里真的敲字 → 自动保存 → PUT 回业务系统）。
 *
 * 用法：node edit-e2e.mjs <base> <filesBase> <apiKey> [mockBase] [outDir]
 */
import { createRequire } from 'node:module'
import { mkdirSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import path from 'node:path'

const require = createRequire(import.meta.url)
const repo = path.resolve(new URL('.', import.meta.url).pathname.slice(1), '..', '..', '..')
const puppeteer = require(path.join(repo, 'tools', 'shot', 'node_modules', 'puppeteer'))

const BASE = (process.argv[2] || 'http://127.0.0.1:5188').replace(/\/$/, '')
const FILES = (process.argv[3] || 'http://127.0.0.1:5199/files').replace(/\/$/, '')
const KEY = process.argv[4] || 'dev-key-change-me'
const MOCK = (process.argv[5] || 'http://127.0.0.1:5199').replace(/\/$/, '')
const OUT = process.argv[6] || path.join(repo, 'output', 'docpreview-test', 'shots')
const TARGET = 'writeback.docx'
const MARK = 'DocPreview 编辑验证 ' + new Date().toISOString().slice(11, 19)

const sha = (buffer) => createHash('sha256').update(buffer).digest('hex')

async function main() {
  mkdirSync(OUT, { recursive: true })
  // 改前/改后都从**业务文件接口**取（本机与真机同一套逻辑，不依赖本地磁盘）
  const before = sha(Buffer.from(await (await fetch(`${FILES}/${TARGET}`)).arrayBuffer()))
  console.log(`写回目标 ${TARGET}，改前 sha256=${before.slice(0, 12)}`)

  const session = await (await fetch(`${BASE}/api/sessions`, {
    method: 'POST',
    headers: { 'X-Api-Key': KEY, 'Content-Type': 'application/json' },
    body: JSON.stringify({
      name: TARGET, readUrl: `${FILES}/${TARGET}`, writeUrl: `${FILES}/${TARGET}`,
      user: 'CONTOSO\\svc-monitoring', mode: 'edit'
    })
  })).json()
  if (!session.editorUrl) throw new Error('建会话失败：' + JSON.stringify(session))

  const browser = await puppeteer.launch({
    executablePath: 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    args: ['--no-sandbox'], defaultViewport: { width: 1440, height: 900 }
  })
  const page = await browser.newPage()
  const logs = []
  page.on('console', (m) => logs.push(m.type() + ': ' + m.text().slice(0, 200)))
  await page.goto(BASE + session.editorUrl, { waitUntil: 'domcontentloaded', timeout: 120000 })

  // 等编辑器 iframe 挂载完成
  await page.waitForSelector('#editorFrame', { timeout: 30000 })
  let editor = null
  for (let i = 0; i < 60 && !editor; i++) {
    await new Promise((r) => setTimeout(r, 1000))
    editor = page.frames().find((f) => f.url().includes('/vendor/casual/embed/embed.html'))
  }
  if (!editor) throw new Error('编辑器 iframe 未挂载')
  await editor.waitForSelector('.docx-editor', { timeout: 60000 })
  console.log('编辑器已挂载，开始输入…')

  // 在正文里真的敲字：先点到文档区域，再输入
  const area = await editor.$('.ProseMirror, [contenteditable="true"], .docx-editor')
  await area.click()
  await page.keyboard.press('End')
  await page.keyboard.type('（' + MARK + '）', { delay: 25 })
  console.log('已输入标记：' + MARK)

  // 等自动保存把内容写回业务系统
  let saved = false
  for (let i = 0; i < 60; i++) {
    await new Promise((r) => setTimeout(r, 1000))
    const text = await page.$eval('#saveText', (el) => el.textContent).catch(() => '')
    if (/已写回|已保存/.test(text)) { saved = true; console.log(`保存状态：${text}`); break }
  }

  await page.screenshot({ path: path.join(OUT, '10-editor-after-edit.png') })

  const after = sha(Buffer.from(await (await fetch(`${FILES}/${TARGET}`)).arrayBuffer()))
  const mockLog = await (await fetch(`${MOCK}/__log`)).json().catch(() => [])
  const puts = mockLog.filter((e) => e.method === 'PUT' && e.path.includes(TARGET))
  const lastPut = puts[puts.length - 1]

  const checks = [
    ['编辑器自动保存触发写回', saved],
    ['业务系统收到 PUT', puts.length > 0],
    ['PUT 带 X-End-User', !!lastPut && /zhangsan/i.test(lastPut.user || '')],
    ['PUT 带 X-Base-Sha256（乐观锁线索）', !!lastPut && (lastPut.baseSha256 || '').length === 64],
    ['业务侧文件内容真的变了', after !== before],
    ['浏览器控制台无致命错误', !logs.some((l) => /pageerror|Uncaught/.test(l))]
  ]

  console.log('\n编辑端到端结果：')
  let failed = 0
  for (const [name, ok] of checks) {
    if (!ok) failed++
    console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name}`)
  }
  console.log(`改前 sha256=${before.slice(0, 12)}  改后 sha256=${after.slice(0, 12)}  PUT 次数=${puts.length}`)
  writeFileSync(path.join(OUT, '..', 'edit-e2e-result.json'),
    JSON.stringify({ at: new Date().toISOString(), mark: MARK, before, after, puts, checks, logs }, null, 2))

  await browser.close()
  process.exit(failed === 0 ? 0 : 1)
}

main().catch((e) => { console.error(e); process.exit(2) })
