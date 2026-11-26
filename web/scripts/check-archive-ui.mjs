// 归档页（/#/archive）UI 回归检查：页签切换 + 搜索 + 分页 + 截图。
//
// 用法（默认连现场中心 API；也可 -Target 换成别的中心）：
//   cd web
//   node scripts/check-archive-ui.mjs
//   $env:ARCHIVE_API_TARGET='http://192.0.2.3:5000'; node scripts/check-archive-ui.mjs
//   # 直接验收已部署的中心（不再起 dev server）：
//   $env:ARCHIVE_UI_URL='http://192.0.2.3:5000'; node scripts/check-archive-ui.mjs
//
// 起 Vite dev（本脚本内联覆盖 /api 代理，不改 vite.config.ts）→ 用本机 Edge 打开归档页 →
// 逐个页签截图 → 断言搜索/分页真的生效 → 汇总控制台错误与失败请求。
import { createServer } from 'vite'
import { chromium } from 'playwright'
import path from 'node:path'
import fs from 'node:fs'

const target = process.env.ARCHIVE_API_TARGET || 'http://192.0.2.3:5000'
const deployedUrl = process.env.ARCHIVE_UI_URL || ''
// 允许写：只有本机/测试中心才置 1；对生产中心只做只读检查，避免误改现场配置
const allowWrite = process.env.ARCHIVE_UI_ALLOW_WRITE === '1'
const baseUrl = deployedUrl || 'http://127.0.0.1:5199'
const root = path.resolve(import.meta.dirname, '..')
const outDir = path.resolve(root, '..', 'output', 'playwright', 'archive-ui')
fs.mkdirSync(outDir, { recursive: true })

const problems = []
const server = deployedUrl ? null : await createServer({
  root,
  server: {
    port: 5199,
    strictPort: true,
    host: '127.0.0.1',
    proxy: { '/api': { target, changeOrigin: true } }
  }
})
if (server) {
  await server.listen()
  console.log(`vite dev ready on ${baseUrl} → api ${target}`)
} else {
  console.log(`直接验收已部署页面 ${baseUrl}`)
}

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const page = await browser.newPage({ viewport: { width: 1600, height: 1000 } })
page.on('console', m => {
  if (m.type() !== 'error') return
  // "Failed to load resource" 交给 response 监听判断（favicon 之类忽略），避免重复计数
  if (/Failed to load resource/.test(m.text())) { console.log('[console]', m.text()); return }
  problems.push(`[console] ${m.text()}`)
  console.log('[console]', m.text())
})
page.on('pageerror', e => { problems.push(`[pageerror] ${e.message}`); console.log('[pageerror]', e.message) })
page.on('requestfailed', r => {
  // 归档页会打开若干外部预览页签，这里只看同源请求
  if (r.url().startsWith(baseUrl)) {
    problems.push(`[requestfailed] ${r.url()} ${r.failure()?.errorText}`)
    console.log('[requestfailed]', r.url(), r.failure()?.errorText)
  }
})
page.on('response', r => {
  if (r.status() < 400) return
  // 浏览器自动请求的 favicon 404 与业务无关，不算问题
  if (/favicon\.ico$/.test(new URL(r.url()).pathname)) return
  problems.push(`[http ${r.status()}] ${r.url()}`)
  console.log('[http]', r.status(), r.url())
})

// 只统计"当前可见页签"里的表格/分页，避免把隐藏页签的表格算进来
const activePane = () => page.locator('.el-tab-pane:visible').first()
const activeRows = () => activePane().locator('.el-table__body-wrapper tbody tr')

async function shot(name) {
  const file = path.join(outDir, `${name}.png`)
  await page.screenshot({ path: file, fullPage: true })
  console.log('saved', file)
}

const results = []
function check(name, ok, detail = '') {
  results.push({ name, ok, detail })
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail ? ' — ' + detail : ''}`)
}

try {
  await page.goto(`${baseUrl}/#/archive`, { waitUntil: 'domcontentloaded' })
  await page.waitForSelector('.archive-tabs', { timeout: 30000 })
  await page.waitForTimeout(3500)

  // 页签：5 个
  const tabLabels = await page.locator('.archive-tabs .el-tabs__item').allInnerTexts()
  check('页签数量=5', tabLabels.length === 5, tabLabels.join(' | ').replace(/\s+/g, ' '))
  await shot('01-概览')

  // 概览 → 状态 chip 跳转到归档项
  const candidateChip = page.locator('.chip', { hasText: '候选待审批' })
  if (await candidateChip.count()) {
    await candidateChip.first().click()
    await page.waitForTimeout(2500)
    const activeTab = (await page.locator('.archive-tabs .el-tabs__item.is-active').innerText()).trim()
    check('概览点击状态卡片跳归档项', activeTab.includes('归档项'), `active=${activeTab}`)
    // 状态筛选被带上
    const statusText = (await page.locator('.status-select').first().innerText()).trim()
    check('跳转时带上状态筛选', statusText.includes('候选'), `status=${statusText}`)
  }

  // 归档项：搜索 + 分页
  await page.locator('.archive-tabs .el-tabs__item', { hasText: '归档项' }).first().click()
  await page.waitForTimeout(1200)
  // 清掉从概览带过来的状态筛选，回到全部
  await page.locator('.status-select').first().hover()
  const clearIcon = page.locator('.status-select .el-select__clear').first()
  if (await clearIcon.count()) { await clearIcon.click({ force: true }); await page.waitForTimeout(1200) }
  const subBefore = (await activePane().locator('.card-sub').first().innerText()).replace(/\s+/g, ' ')
  const rowsBefore = await activeRows().count()
  check('归档项表格渲染', rowsBefore > 0, `rows=${rowsBefore}; ${subBefore}`)
  check('每页条数生效（不超过 20 行）', rowsBefore <= 20, `rows=${rowsBefore}`)

  const firstId = await activeRows().first().locator('td').nth(1).innerText()
  const searchInput = page.locator('.search-input input').first()
  // 用第一行的归档 ID 前缀搜索：结果必须收窄到 1 行，否则说明搜索没生效
  const probe = firstId.trim().slice(0, 12)
  await searchInput.fill(probe)
  await page.waitForTimeout(2500)
  const rowsAfterSearch = await activeRows().count()
  const subAfter = (await activePane().locator('.card-sub').first().innerText()).replace(/\s+/g, ' ')
  check('搜索生效（结果收窄）', rowsAfterSearch > 0 && rowsAfterSearch < rowsBefore, `rows=${rowsBefore}→${rowsAfterSearch}; ${subAfter}`)
  check('搜索命中行仍是目标行', (await activeRows().first().locator('td').nth(1).innerText()).trim() === firstId.trim())
  await shot('02-归档项-搜索')

  // 输入框保持焦点时按 Enter 不应报错
  await searchInput.press('Enter')
  await page.waitForTimeout(800)
  await searchInput.fill('')
  await page.waitForTimeout(1800)
  check('清空搜索后恢复', (await activeRows().count()) === rowsBefore, `rows=${await activeRows().count()}`)

  // 分页：切到第 2 页，首行应与第 1 页不同
  const pager = activePane().locator('.pager .el-pagination')
  check('分页组件存在', await pager.count() > 0)
  const nextBtn = pager.locator('.btn-next')
  if (await nextBtn.isEnabled()) {
    const page1First = await activeRows().first().locator('td').nth(1).innerText()
    await nextBtn.click()
    await page.waitForTimeout(900)
    const page2First = await activeRows().first().locator('td').nth(1).innerText()
    check('翻页内容变化', page1First !== page2First, `${page1First} → ${page2First}`)
    await shot('03-归档项-第2页')
    await pager.locator('.btn-prev').click()
    await page.waitForTimeout(600)
  } else {
    check('翻页内容变化', true, '数据不足一页，跳过')
  }

  // 勾选一行 → 批量按钮可用（跨页保留选择的依据）
  const firstCheckbox = activeRows().first().locator('.el-checkbox')
  if (await firstCheckbox.count()) {
    await firstCheckbox.click()
    await page.waitForTimeout(400)
    const batchBtn = page.locator('.toolbar-right button', { hasText: '批量审批' })
    check('勾选后批量按钮可用', await batchBtn.isEnabled(), await batchBtn.innerText())
    await firstCheckbox.click()
  }

  // 其余页签逐个打开截图
  for (const [label, file] of [['归档策略', '04-归档策略'], ['任务监控', '05-任务监控'], ['打开观测', '06-打开观测']]) {
    await page.locator('.archive-tabs .el-tabs__item', { hasText: label }).first().click()
    await page.waitForTimeout(2000)
    const panes = page.locator('.el-tab-pane')
    const visible = await page.locator('.el-tab-pane:visible').count()
    check(`${label} 页签可见`, visible === 1, `visiblePanes=${visible}/${await panes.count()}`)
    await shot(file)
  }

  // 归档策略：搜索框存在且能过滤
  await page.locator('.archive-tabs .el-tabs__item', { hasText: '归档策略' }).first().click()
  await page.waitForTimeout(1200)
  const policyRows = await activeRows().count()
  const policySearch = activePane().locator('.search-input input').first()
  await policySearch.fill('zzz-不存在的策略-zzz')
  await page.waitForTimeout(600)
  const policyRowsAfter = await activeRows().count()
  check('策略搜索生效', policyRowsAfter < policyRows || (policyRows === 0 && policyRowsAfter === 0), `rows=${policyRows}→${policyRowsAfter}`)
  check('策略列表每页条数生效', policyRows <= 10, `rows=${policyRows}`)
  await policySearch.fill('')
  await page.waitForTimeout(400)

  // 页头"新建归档策略"弹窗在任意页签都能打开（弹窗已移出页签）
  await page.locator('.head-actions button', { hasText: '新建归档策略' }).click()
  await page.waitForTimeout(900)
  const dialogVisible = await page.locator('.el-dialog', { hasText: '新建归档策略' }).isVisible()
  check('新建策略弹窗可打开', dialogVisible)
  await page.locator('.el-dialog', { hasText: '新建归档策略' }).locator('button', { hasText: '取消' }).click()
  await page.waitForTimeout(500)

  // 存储设置弹窗
  await page.locator('.head-actions button', { hasText: '存储设置' }).click()
  await page.waitForTimeout(1500)
  const settingsDialog = page.locator('.el-dialog', { hasText: '存储设置' })
  const settingsVisible = await settingsDialog.isVisible()
  check('存储设置弹窗可打开', settingsVisible)
  // 新增：只读打开入口 URL 字段（与用户还原入口并列，页面可编辑）
  const restoreItem = settingsDialog.locator('.el-form-item', { hasText: '用户还原入口 URL' })
  const openItem = settingsDialog.locator('.el-form-item', { hasText: '只读打开入口 URL' })
  check('存储设置含用户还原入口 URL', await restoreItem.count() > 0)
  check('存储设置含只读打开入口 URL', await openItem.count() > 0)
  await shot('07-存储设置')

  if (allowWrite && await openItem.count()) {
    const probeUrl = `${baseUrl}/api/archive/open`
    const openInput = openItem.locator('input').first()
    await openInput.fill(probeUrl)
    await settingsDialog.locator('button', { hasText: '保存' }).click()
    await page.waitForTimeout(1800)
    await page.locator('.head-actions button', { hasText: '存储设置' }).click()
    await page.waitForTimeout(1500)
    const roundTrip = await page.locator('.el-dialog', { hasText: '存储设置' })
      .locator('.el-form-item', { hasText: '只读打开入口 URL' }).locator('input').first().inputValue()
    check('只读打开入口 URL 保存后回读一致', roundTrip === probeUrl, `saved=${probeUrl} read=${roundTrip}`)
    await page.locator('.el-dialog', { hasText: '存储设置' }).locator('button', { hasText: '取消' }).click()
    await page.waitForTimeout(400)
  }
  const stillOpen = page.locator('.el-dialog', { hasText: '存储设置' })
  if (await stillOpen.isVisible().catch(() => false)) {
    await stillOpen.locator('button', { hasText: '取消' }).click()
    await page.waitForTimeout(400)
  }
  // 概览的存储信息里也要能看到只读打开入口
  await page.locator('.archive-tabs .el-tabs__item', { hasText: '概览' }).first().click()
  await page.waitForTimeout(1500)
  const overviewText = await activePane().innerText()
  check('概览显示只读打开入口', /只读打开入口/.test(overviewText))
} catch (e) {
  problems.push(`[fatal] ${e.message}`)
  console.log('[fatal]', e.message)
  try { await shot('99-失败现场') } catch { /* 截图失败就算了 */ }
} finally {
  await browser.close()
  if (server) await server.close()
}

const failed = results.filter(r => !r.ok)
console.log('\n=== 结果 ===')
for (const r of results) console.log(`${r.ok ? 'PASS' : 'FAIL'} ${r.name}${r.detail ? ' — ' + r.detail : ''}`)
console.log(`断言 ${results.length - failed.length}/${results.length} 通过；控制台/网络问题 ${problems.length} 条`)
console.log(problems.length === 0 && failed.length === 0 ? 'ARCHIVE-UI PASS' : 'ARCHIVE-UI FAIL')
process.exitCode = (problems.length === 0 && failed.length === 0) ? 0 : 2
