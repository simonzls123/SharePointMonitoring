// 截"从扫描结果选择文件夹（树形）"对话框：打开归档页 → 新建策略 → 填站点 → 点"从扫描结果选择" → 截对话框。
// 用法（环境变量）：SHOT_BASE / SHOT_TAG / SHOT_SITE
const puppeteer = require('puppeteer');
const path = require('path');
const fs = require('fs');

const base = (process.env.SHOT_BASE || 'http://192.0.2.3:5000').replace(/\/$/, '');
const tag = process.env.SHOT_TAG || 'tree';
const siteUrl = process.env.SHOT_SITE || 'http://win-0hcos5to4j1/sites/IncSyncTgtSite';
const outDir = path.resolve(process.env.SHOT_OUT || path.join(__dirname, '..', '..', 'output', 'playwright', 'e2e'));
fs.mkdirSync(outDir, { recursive: true });
const sleep = ms => new Promise(r => setTimeout(r, ms));

(async () => {
  const edge = process.env.SHOT_BROWSER || 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe';
  const opts = { headless: 'new', args: ['--no-sandbox', '--disable-gpu', '--hide-scrollbars'] };
  if (fs.existsSync(edge)) opts.executablePath = edge;
  const browser = await puppeteer.launch(opts);
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 1000, deviceScaleFactor: 1.4 });
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => {
    localStorage.setItem('spm.role', 'SystemAdmin');
    localStorage.setItem('spm.actor', 'CONTOSO\\svc-monitoring');
  });
  await page.goto(base + '/#/archive', { waitUntil: 'domcontentloaded' });
  await page.reload({ waitUntil: 'domcontentloaded' });
  await sleep(4500);

  // 1) 打开"新建归档策略"对话框
  const opened = await page.evaluate(() => {
    const btn = Array.from(document.querySelectorAll('button')).find(b => (b.textContent || '').includes('新建归档策略'));
    if (!btn) return false;
    btn.click();
    return true;
  });
  console.log('open dialog:', opened);
  await sleep(1500);

  // 2) 在"Site 范围"输入框里填站点（Vue 需要原生 setter + input 事件）
  const filled = await page.evaluate((url) => {
    const dlg = document.querySelector('.el-dialog');
    if (!dlg) return false;
    const inputs = Array.from(dlg.querySelectorAll('input'));
    // 选"Site 范围"输入框（placeholder 含 sites/）；找不到再退回第一个
    const input = inputs.find(i => (i.placeholder || '').includes('sites/')) || inputs[0];
    if (!input) return false;
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(input, url);
    input.dispatchEvent(new Event('input', { bubbles: true }));
    input.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  }, siteUrl);
  console.log('fill site:', filled);
  await sleep(800);

  // 3) 点"浏览网站集目录"按钮（文件夹那一行右侧）→ 打开"网站集 → 目录"树
  const clicked = await page.evaluate(() => {
    const dlg = document.querySelector('.el-dialog');
    const btn = Array.from((dlg || document).querySelectorAll('button'))
      .find(b => /浏览网站集目录|从扫描结果选择|选择目录/.test(b.textContent || ''));
    if (!btn) return false;
    btn.click();
    return true;
  });
  console.log('open picker:', clicked);
  await sleep(5000);

  // 4) 截"文件夹选择器"对话框（裁剪到可视区，最高 1250px）
  const file = path.join(outDir, `${tag}-00-树形文件夹选择器.png`);
  // 对话框是 fixed 居中：直接整屏截图最稳妥（clip 与页面滚动坐标不一致会裁偏，现场踩过）
  await page.screenshot({ path: file });
  console.log('saved', file);
  await browser.close();
})().catch(e => { console.error('SHOT FAILED:', e.message); process.exit(1); });
