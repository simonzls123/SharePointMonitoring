/**
 * 生产级：用**真实 UI 点击**验证两条最关键的写路径（不直接打 API）
 *   1) 规则配置：启用开关（即时生效）+ 阈值保存按钮
 *   2) Agent 管理：模块开关对话框（三态 + 修改原因 + 保存）→ 中心三态变化
 * 每一步都用 API 回读校验，并在结束时**还原原值**（幂等，可反复跑）。
 *
 * 用法：
 *   node scripts/check-write-paths.mjs
 *   $env:UI_URL='http://192.0.2.3:5000'; node scripts/check-write-paths.mjs
 */
import { chromium } from 'playwright'

const base = process.env.UI_URL || 'http://192.0.2.3:5000'
const api = process.env.API_URL || base
const H = { 'X-User': 'domain\\sp.admin', 'X-Role': 'SystemAdmin' }
const json = async (path, init) => {
  const r = await fetch(api + path, { headers: { ...H, 'Content-Type': 'application/json' }, ...init })
  return { status: r.status, body: r.status === 204 ? null : await r.json().catch(() => null) }
}
const problems = []
const ok = (cond, label, extra = '') => {
  console.log(`${cond ? 'PASS' : 'FAIL'} ${label}${extra ? ' — ' + extra : ''}`)
  if (!cond) problems.push(label)
}

// —— 0) 选一条**已停用**的规则（改它不影响预警评估），没有就用第一条 ——
const rulesResp = await json('/api/rules')
const rules = rulesResp.body.items || []
const rule = rules.find((r) => !r.enabled) || rules[0]
console.log(`目标规则：${rule.ruleCode} 启用=${rule.enabled} 黄=${rule.yellowThreshold} 红=${rule.redThreshold}`)

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const page = await (await browser.newContext({ viewport: { width: 1600, height: 950 } })).newPage()
const errs = []
page.on('pageerror', (e) => errs.push('PAGEERROR ' + e.message))
page.on('console', (m) => { if (m.type() === 'error' && !/favicon|Failed to load resource/.test(m.text())) errs.push('CONSOLE ' + m.text()) })

// ============ 1) 规则配置：阈值保存 ============
await page.goto(`${base}/#/rules`, { waitUntil: 'domcontentloaded' })
await page.waitForTimeout(3500)
const search = page.locator('.ps-search input:visible').first()
await search.fill(rule.ruleCode)
await page.waitForTimeout(800)

const row = page.locator('.el-table__body tr', { hasText: rule.ruleCode }).first()
ok(await row.count() > 0, '规则行可见', rule.ruleCode)

const yellowInput = row.locator('input').nth(0)
const newYellow = Number(rule.yellowThreshold || 0) + 7
await yellowInput.fill(String(newYellow))
await row.getByRole('button', { name: '保存' }).click()
await page.waitForTimeout(1500)
let after = (await json('/api/rules')).body.items.find((r) => r.id === rule.id)
ok(Number(after.yellowThreshold) === newYellow, 'UI 保存阈值已落库', `期望 ${newYellow} 实际 ${after.yellowThreshold}`)

// 还原
await yellowInput.fill(String(rule.yellowThreshold))
await row.getByRole('button', { name: '保存' }).click()
await page.waitForTimeout(1500)
after = (await json('/api/rules')).body.items.find((r) => r.id === rule.id)
ok(Number(after.yellowThreshold) === Number(rule.yellowThreshold), '阈值已还原', `${after.yellowThreshold}`)

// 启用开关（即时生效）
// 注意：**停用会弹确认框**（现场实测 el-message-box「停用确认」），必须点确定。
// 该规则此时启用；脚本把它停用约 2 秒再恢复——停用窗口远小于 Worker 评估间隔，不影响告警状态。
const confirmBox = page.locator('.el-overlay-message-box')
async function toggleSwitch() {
  await row.locator('.el-switch').click()
  await page.waitForTimeout(700)
  if (await confirmBox.isVisible().catch(() => false)) {
    await confirmBox.getByRole('button', { name: /确定|确认/ }).first().click()
  }
  await page.waitForTimeout(1500)
}
await toggleSwitch()
after = (await json('/api/rules')).body.items.find((r) => r.id === rule.id)
ok(after.enabled === !rule.enabled, 'UI 切换启用已落库', `enabled=${after.enabled}`)
await toggleSwitch()   // 还原
after = (await json('/api/rules')).body.items.find((r) => r.id === rule.id)
ok(after.enabled === rule.enabled, '启用状态已还原', `enabled=${after.enabled}`)

// ============ 2) Agent 管理：模块开关对话框 ============
const nodeId = 22   // WIN-0HCOS5TO4J1（监测 Agent）
const moduleKey = 'IisAppPools'   // 状态类、5 分钟一次，短暂关闭影响最小
const before = (await json(`/api/server-nodes/${nodeId}/agent-modules`)).body
const modBefore = before.items.find((m) => m.moduleKey === moduleKey)
console.log(`目标模块：${moduleKey} 远程模式=${modBefore.remoteOverrideMode} 生效=${modBefore.effectiveEnabled}`)

await page.goto(`${base}/#/agents`, { waitUntil: 'domcontentloaded' })
await page.waitForTimeout(3500)
const agentRow = page.locator('.el-table__body tr', { hasText: 'WIN-0HCOS5TO4J1' }).first()
await agentRow.getByRole('button', { name: '模块开关' }).click()
await page.waitForTimeout(2500)
ok(await page.locator('.el-dialog').isVisible(), '模块开关对话框已打开')

const dialog = page.locator('.el-dialog')
await dialog.locator('input[placeholder*="修改原因"]').fill('codex UI 写路径演练')
const modRow = dialog.locator('.el-table__body tr', { hasText: moduleKey }).first()
await modRow.locator('.el-select').click()
await page.waitForTimeout(600)
await page.locator('.el-select-dropdown__item', { hasText: '强制关闭' }).first().click()
await page.waitForTimeout(400)
await modRow.getByRole('button', { name: '保存' }).click()
await page.waitForTimeout(2500)
let state = (await json(`/api/server-nodes/${nodeId}/agent-modules`)).body
let mod = state.items.find((m) => m.moduleKey === moduleKey)
ok(mod.remoteOverrideMode === 'Disabled', 'UI 下发强制关闭已落库', `mode=${mod.remoteOverrideMode} 期望版本=${state.desiredConfigVersion}`)

// 还原为跟随本地
await dialog.locator('input[placeholder*="修改原因"]').fill('codex UI 写路径演练：还原')
await modRow.locator('.el-select').click()
await page.waitForTimeout(600)
await page.locator('.el-select-dropdown__item', { hasText: '跟随本地' }).first().click()
await page.waitForTimeout(400)
await modRow.getByRole('button', { name: '保存' }).click()
await page.waitForTimeout(2500)
state = (await json(`/api/server-nodes/${nodeId}/agent-modules`)).body
mod = state.items.find((m) => m.moduleKey === moduleKey)
ok(mod.remoteOverrideMode === modBefore.remoteOverrideMode, '模块远程模式已还原', `${mod.remoteOverrideMode}`)

console.log(`\n控制台/页面错误：${errs.length ? errs.slice(0, 5).join(' | ') : '无'}`)
console.log(problems.length ? `\n❌ ${problems.length} 项未通过` : '\n✅ UI 写路径全部通过')
await browser.close()
process.exitCode = problems.length ? 1 : 0
