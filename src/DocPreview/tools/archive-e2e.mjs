/**
 * 归档 ↔ DocPreview 端到端（真机、真浏览器、逐步截图）。
 *
 * 链路：
 *   ① SharePoint 里的归档占位 → ② 归档中心 /api/archive/open/{id}/{name}（浏览器打开页）
 *   → ③ 页面内嵌 DocPreview 查看器（服务端带票据读归档流）
 *   → ④ 切编辑模式 → 在编辑器里改 → 自动写回归档中心 → ⑤ 归档中心 SHA256 变化 + 只读复核
 *
 * 用法：node archive-e2e.mjs <centerBase> <archiveId> <fileName> [outDir]
 */
import { createRequire } from 'node:module'
import { mkdirSync, writeFileSync } from 'node:fs'
import { createHash } from 'node:crypto'
import path from 'node:path'

const require = createRequire(import.meta.url)
const repo = path.resolve(new URL('.', import.meta.url).pathname.slice(1), '..', '..', '..')
const puppeteer = require(path.join(repo, 'tools', 'shot', 'node_modules', 'puppeteer'))

const CENTER = (process.argv[2] || 'http://192.0.2.3:5000').replace(/\/$/, '')
const ARCHIVE_ID = process.argv[3] || 'ARC-CODEX-SPFULL-DOCX'
const FILE_NAME = process.argv[4] || '功能介绍.docx'
const OUT = process.argv[5] || path.join(repo, 'docs', 'prd-archive-agent', 'images', 'archive-docpreview-e2e')
const USER = 'CONTOSO\\svc-monitoring'
const HEADERS = { 'X-User': USER }

const sleep = (ms) => new Promise((r) => setTimeout(r, ms))
const steps = []

async function centerGet(p) {
  const r = await fetch(CENTER + p, { headers: HEADERS })
  if (!r.ok) throw new Error(`GET ${p} → HTTP ${r.status}`)
  return r.json()
}

async function itemInfo() {
  // 现场踩坑（2026-09-23）：原来固定查 status=Archived，项一旦被还原成 Restored 就"找不到归档项"，
  // 而写回/预览对 Restored 项同样有效。改成按关键字（归档 ID）查，不限定状态。
  const data = await centerGet(`/api/archive/items?keyword=${encodeURIComponent(ARCHIVE_ID)}`)
  const item = data.items.find((i) => i.archiveId === ARCHIVE_ID)
  if (!item) throw new Error(`找不到归档项 ${ARCHIVE_ID}`)
  return item
}

async function main() {
  mkdirSync(OUT, { recursive: true })
  const before = await itemInfo()
  console.log(`归档项 ${before.archiveId} / ${before.fileName} / ${before.fileLength}B / sha=${String(before.sha256).slice(0, 12)}`)

  const browser = await puppeteer.launch({
    executablePath: 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    args: ['--no-sandbox'], defaultViewport: { width: 1440, height: 900 }
  })
  const page = await browser.newPage()
  page.setDefaultNavigationTimeout(60000)
  page.setDefaultTimeout(30000)
  await page.setExtraHTTPHeaders(HEADERS)
  const pageErrors = []
  page.on('pageerror', (e) => pageErrors.push(e.message))

  const shot = async (name, note) => {
    const file = path.join(OUT, name + '.png')
    await page.bringToFront().catch(() => { })
    await page.screenshot({ path: file })
    const state = await page.evaluate(() => {
      const f = document.querySelector('iframe.frame')
      return {
        title: document.title,
        hasIframe: !!f,
        iframeSrc: f ? f.getAttribute('src') : '',
        fileName: (document.querySelector('.name') || {}).textContent || '',
        pills: Array.from(document.querySelectorAll('.pill')).map((p) => p.textContent.trim()).join(' / '),
        bodyText: document.body.innerText.slice(0, 160)
      }
    }).catch(() => ({}))
    steps.push({ name, note, file, state })
    console.log(`  [shot] ${name} ${note} → iframe=${state.hasIframe} ${state.pills || ''}`)
  }

  // ---------- ① SP 端在线打开页（浏览器点占位后的落点）----------
  const openUrl = `${CENTER}/api/archive/open/${encodeURIComponent(ARCHIVE_ID)}/${encodeURIComponent(FILE_NAME)}`
  console.log('打开 ' + openUrl)
  await page.goto(openUrl, { waitUntil: 'domcontentloaded' })
  await sleep(1500)
  await shot('01-open-page-loading', 'SP 端在线打开页（首屏，内嵌 DocPreview）')

  // 等内嵌的 DocPreview 把文档画出来
  const frame = page.frames().find((f) => f.url().includes(':8080/s/'))
  if (frame) {
    await frame.waitForSelector('#host canvas', { timeout: 180000 }).catch(() => { })
    await sleep(2500)
  }
  await shot('02-rendered-in-sp-page', '归档文档已在 SP 端页面里在线渲染（DocPreview 内嵌）')

  // ---------- ② 编辑模式 ----------
  await page.goto(openUrl + '?mode=edit', { waitUntil: 'domcontentloaded' })
  await sleep(2000)
  // 编辑器是「打开页 iframe(8080/e/token) → 内嵌 casual embed iframe」两层，
  // 直接在所有 frame 里轮询找 embed（不要只找第一层，否则永远等不到）。
  let editorFrame = null
  for (let i = 0; i < 90 && !editorFrame; i++) {
    editorFrame = page.frames().find((f) => f.url().includes('casual/embed/embed.html')) || null
    if (!editorFrame) await sleep(1000)
  }
  await shot('03-editor-mode', '切到编辑模式（DocPreview 编辑器 + 归档中心写回 URL）')

  const mark = '【归档编辑验证 ' + new Date().toISOString().slice(11, 19) + '】'
  if (editorFrame) {
    // 大文档（>5MB）编辑器载入更慢：现场实测 90s 不够 → 这里放宽到 180s，并把"有没有拿到可编辑区"打出来
    await editorFrame.waitForSelector('.docx-editor', { timeout: 180000 }).catch(() => { })
    await sleep(2500)
    const area = await editorFrame.$('.ProseMirror, [contenteditable="true"], .docx-editor')
    console.log('  编辑器可编辑区：' + (area ? '已找到' : '未找到（检查 .docx-editor/ProseMirror 选择器）'))
    if (area) {
      await area.click()
      await page.keyboard.press('End')
      await page.keyboard.type('（' + mark + '）', { delay: 25 })
      await sleep(1200)
      await shot('04-typing', '在编辑器里真实输入：' + mark)
    }
  } else {
    console.log('  ！未找到编辑器 iframe')
  }

  // 等自动保存写回归档中心
  let saved = false
  for (let i = 0; i < 20; i++) {
    await sleep(1000)
    const txt = await page.evaluate(() => {
      const el = Array.from(document.querySelectorAll('*')).find((e) => e.children.length === 0 && /已写回|已保存/.test(e.textContent || ''))
      return el ? el.textContent.trim() : ''
    }).catch(() => '')
    if (txt) { saved = true; console.log('  保存状态：' + txt); break }
  }
  if (!saved) {
    // 现场实测（2026-09-23）：编辑器的"自动保存"不是每次都触发（第 5 次跑状态一直停在"已就绪"，
    // 但界面上有明确的"保存"按钮）。脚本按用户的真实操作兜底点一次保存。
    const editorPage = page.frames().find((f) => f.url().includes(':8080/e/'))
    if (editorPage) {
      const btn = await editorPage.$('#saveNow').catch(() => null)
      if (btn) {
        console.log('  自动保存未触发 → 点击编辑器"保存"按钮')
        await btn.click().catch(() => { })
        for (let i = 0; i < 60; i++) {
          await sleep(1000)
          const txt = await page.evaluate(() => {
            const el = Array.from(document.querySelectorAll('*')).find((e) => e.children.length === 0 && /已写回|已保存/.test(e.textContent || ''))
            return el ? el.textContent.trim() : ''
          }).catch(() => '')
          if (txt) { saved = true; console.log('  保存状态（手动保存后）：' + txt); break }
        }
      } else {
        console.log('  ！未找到编辑器保存按钮 #saveNow')
      }
    } else {
      console.log('  ！未找到编辑器页面 frame（:8080/e/）')
    }
  }
  await shot('05-saved', saved ? '保存成功：已写回归档中心' : '等待保存（见控制台）')

  // ---------- ③ 归档中心核对 ----------
  const after = await itemInfo()
  const changed = after.sha256 !== before.sha256
  const ratio = before.fileLength > 0 ? (after.fileLength / before.fileLength) : 0
  console.log(`归档 SHA256：${String(before.sha256).slice(0, 12)} → ${String(after.sha256).slice(0, 12)}  变化=${changed}  大小 ${before.fileLength} → ${after.fileLength}（${ratio.toFixed(2)}x）`)
  // 现场缺陷（2026-09-23，两次踩坑）：这一步原来用 page.goto/page.evaluate 在浏览器里打开中心 JSON ——
  // ① JSON 导航不触发 domcontentloaded，直接超时；② 页面此时还挂着**编辑器（重页面）**，
  // page.evaluate 会撞 CDP 的 Runtime.callFunctionOn 超时（protocolTimeout）。
  // 结论：核对一律走 **Node 侧 fetch**（本文件顶部的 centerGet），只在页面里做"重新只读打开"这一步截图。
  const json = await centerGet(`/api/archive/items?keyword=${encodeURIComponent(FILE_NAME)}`).catch(() => null)
  console.log('  中心侧核对：' + JSON.stringify(json && json.items && json.items[0] ? {
    archiveId: json.items[0].archiveId, status: json.items[0].status,
    fileLength: json.items[0].fileLength, sha256: String(json.items[0].sha256).slice(0, 12)
  } : json))

  // 体积异常提示（编辑器重复打包媒体时中心会记录 WriteBackSizeAnomaly 事件）
  const events = await centerGet(`/api/archive/items/${encodeURIComponent(ARCHIVE_ID)}`).catch(() => null)
  if (events && events.events) {
    const anomaly = events.events.find((e) => e.eventType === 'WriteBackSizeAnomaly')
    if (anomaly) console.log('  ！体积异常事件：' + anomaly.message)
  }
  if (ratio >= 1.5) console.log(`  ！体积放大 ${ratio.toFixed(2)}x（原始 ${before.fileLength}B → ${after.fileLength}B）`)

  // 现场缺陷（2026-09-23）：在原页面（此时还挂着编辑器）上 goto 会 60s 超时 → **另开一个干净页面**再核对
  const page2 = await browser.newPage()
  await page2.setExtraHTTPHeaders(HEADERS)
  try {
    await page2.goto(openUrl, { waitUntil: 'domcontentloaded', timeout: 60000 })
    const frame3 = page2.frames().find((f) => f.url().includes(':8080/s/'))
    if (frame3) { await frame3.waitForSelector('#host canvas', { timeout: 180000 }).catch(() => { }); await sleep(2500) }
    const file = path.join(OUT, '07-reopen-after-save.png')
    await page2.screenshot({ path: file })
    steps.push({ name: '07-reopen-after-save', note: '重新只读打开：归档里已经是编辑后的内容', file })
    console.log('  [shot] 07-reopen-after-save 重新只读打开 → 已截图')
  } catch (e) {
    console.log('  ！重新打开截图失败（不影响结论）：' + String(e).slice(0, 140))
  } finally {
    await page2.close().catch(() => { })
  }

  await browser.close()

  const report = {
    at: new Date().toISOString(), center: CENTER, archiveId: ARCHIVE_ID, fileName: FILE_NAME,
    before: { sha256: before.sha256, length: before.fileLength },
    after: { sha256: after.sha256, length: after.fileLength },
    contentChanged: changed, saved, mark, pageErrors, steps
  }
  writeFileSync(path.join(OUT, 'archive-e2e.json'), JSON.stringify(report, null, 2))
  console.log(`\n完成：${steps.length} 张截图 → ${OUT}`)
  if (!changed) { console.log('！！归档内容未变化，写回链路有问题'); process.exitCode = 1 }
}

main().catch((e) => { console.error(e); process.exit(2) })
