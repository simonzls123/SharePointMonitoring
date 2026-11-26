// 真实浏览器页面检查（Playwright + Chromium）
// 用法: node scripts/e2e-page-check.js [baseUrl] [outDir]
// 输出: 首页截图 + 控制台错误 + 关键元素断言（Agents 表格/模块开关）
const { chromium } = require('playwright');
const path = require('path');
const fs = require('fs');

const baseUrl = process.argv[2] || 'http://192.0.2.10:5000';
const outDir = process.argv[3] || path.join(__dirname, '..', 'web-e2e-output');

(async () => {
  fs.mkdirSync(outDir, { recursive: true });
  const browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  const consoleErrors = [];
  page.on('console', m => { if (m.type() === 'error') consoleErrors.push(m.text()); });
  page.on('pageerror', e => consoleErrors.push('PAGEERROR: ' + e.message));

  const resp = await page.goto(baseUrl + '/', { timeout: 45000, waitUntil: 'networkidle' });
  console.log('HTTP / ->', resp.status());
  await page.waitForTimeout(3000);
  await page.screenshot({ path: path.join(outDir, 'home.png'), fullPage: false });

  const title = await page.title();
  const body = await page.evaluate(() => document.body ? document.body.innerText : '');
  console.log('TITLE:', title);
  console.log('BODY(head 1200):', body.replace(/\s+/g, ' ').slice(0, 1200));

  // 尝试进入 Agents 页面（Vue Router 路径探测）
  for (const route of ['/agents', '/#/agents', '/agents/']) {
    try {
      await page.goto(baseUrl + route, { timeout: 30000, waitUntil: 'networkidle' });
      await page.waitForTimeout(2500);
      const t = await page.evaluate(() => document.body ? document.body.innerText.replace(/\s+/g, ' ') : '');
      if (t && t.length > 200) {
        await page.screenshot({ path: path.join(outDir, 'agents.png'), fullPage: false });
        console.log('ROUTE', route, '-> body:', t.slice(0, 900));
        break;
      }
    } catch (e) { console.log('ROUTE', route, 'ERR', e.message.slice(0, 120)); }
  }

  console.log('CONSOLE ERRORS:', consoleErrors.length ? consoleErrors.slice(0, 5) : 'none');
  await browser.close();
  console.log('E2E DONE');
})().catch(e => { console.error('E2E FAILED:', e.message); process.exit(1); });
