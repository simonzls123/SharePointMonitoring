import { chromium } from 'playwright'
import fs from 'node:fs'
import path from 'node:path'

const base = (process.env.UI_URL || 'http://192.0.2.3:5000').replace(/\/$/, '')
const outDir = path.resolve(import.meta.dirname, '..', '..', 'output', 'playwright', 'role-evidence')
fs.mkdirSync(outDir, { recursive: true })

const captures = [
  { route: '/overview', name: 'overview' },
  { route: '/agents', name: 'agents' },
  { route: '/agents', name: 'agents-spool', tab: '日志采集进度' },
  { route: '/server-health', name: 'server-health-performance' },
  { route: '/server-health', name: 'server-health-pools-services', tab: '应用池与服务' },
  { route: '/process-activity', name: 'process-activity' },
  { route: '/sql', name: 'sql-collector' },
  { route: '/sql', name: 'sql-top-query', tab: 'Top SQL' },
  { route: '/capacity', name: 'capacity-and-farm' },
  { route: '/sites', name: 'farm-inventory-sites' }
]

const browser = await chromium.launch({ channel: 'msedge', headless: true })
const context = await browser.newContext({ viewport: { width: 1600, height: 1000 }, deviceScaleFactor: 1 })
const results = []

async function settle(page, ms = 2500) {
  await page.waitForTimeout(ms)
  await page.waitForFunction(() => {
    const visible = element => !!element && element.offsetParent !== null && element.getBoundingClientRect().height > 0
    return ![...document.querySelectorAll('.el-loading-mask')].some(visible)
  }, null, { timeout: 20000 }).catch(() => {})
}

for (const capture of captures) {
  const page = await context.newPage()
  const errors = []
  page.on('pageerror', error => errors.push('PAGEERROR ' + error.message))
  page.on('console', message => {
    if (message.type() === 'error' && !/favicon|Failed to load resource/.test(message.text())) {
      errors.push('CONSOLE ' + message.text())
    }
  })

  await page.goto(`${base}/#${capture.route}`, { waitUntil: 'domcontentloaded', timeout: 60000 })
  await settle(page)
  if (capture.tab) {
    await page.getByRole('tab', { name: new RegExp(capture.tab.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')) })
      .first().click({ timeout: 8000 })
    await settle(page, 1500)
  }

  const file = path.join(outDir, `${capture.name}.png`)
  await page.screenshot({ path: file })
  const body = (await page.innerText('body')).replace(/\s+/g, ' ').slice(0, 280)
  results.push({ ...capture, file, title: await page.title(), errors, body })
  await page.close()
}

fs.writeFileSync(path.join(outDir, 'manifest.json'), JSON.stringify(results, null, 2), 'utf8')
console.log(JSON.stringify({ outDir, captures: results.map(({ name, file, title, errors }) => ({ name, file, title, errors })) }, null, 2))
await browser.close()
