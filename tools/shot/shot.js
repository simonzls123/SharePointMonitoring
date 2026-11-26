// 用 puppeteer 自带 Chromium 逐页截图，存为 PNG 文件。
// 关键：本系统用 el-container(100vh)+el-main(overflow:auto) 固定布局，
// 内容在 el-main 内部滚动，文档本身只有一屏高，直接 fullPage 会“截不全”。
// 解决：截图前注入覆盖样式，把 el-main / el-scrollbar / html/body 的固定高度+overflow 撑开，
// 让文档真实增高到全部内容，再滚动一遍触发懒渲染，最后 fullPage 截全。
// 用法: node shot.js http://localhost:<port>
const puppeteer = require('puppeteer');
const path = require('path');
const fs = require('fs');

const base = (process.argv[2] || 'http://localhost:5173').replace(/\/$/, '');
const outDir = path.resolve(__dirname, '..', '..', 'docs', 'images', 'shots');
fs.mkdirSync(outDir, { recursive: true });

const sleep = ms => new Promise(r => setTimeout(r, ms));

const pages = [
  ['/overview', 'overview.png'],
  ['/sites', 'sites.png'],
  ['__site_detail__', 'site-detail.png'],
  ['/iis', 'iis.png'],
  ['/sql', 'sql.png'],
  ['/alerts', 'alerts.png'],
  ['/user-audit', 'user-audit.png'],
  ['/archive', 'archive.png'],
  ['__restore__', 'restore-portal.png'],
  ['/reports', 'reports.png'],
  ['/rules', 'rules.png'],
  ['/notification', 'notification.png'],
  ['/agents', 'agents.png'],
];

// 撑开内部滚动容器，让 fullPage 能截到全部内容
function injectExpandCss(page) {
  return page.evaluate(() => {
    const ID = '__shotfix__';
    let s = document.getElementById(ID);
    if (!s) { s = document.createElement('style'); s.id = ID; document.head.appendChild(s); }
    s.textContent = `
      html, body, #app { height: auto !important; min-height: 100% !important; overflow: visible !important; }
      .el-container { height: auto !important; min-height: 100vh !important; }
      .el-main { height: auto !important; max-height: none !important; overflow: visible !important; }
      .el-aside { height: auto !important; }
      .el-scrollbar, .el-scrollbar__wrap, .el-scrollbar__view {
        max-height: none !important; height: auto !important; overflow: visible !important; }
      .el-table, .el-table__inner-wrapper, .el-table__body-wrapper {
        max-height: none !important; height: auto !important; overflow: visible !important; }
    `;
  });
}
async function scrollThrough(page) {
  await page.evaluate(async () => {
    const nap = ms => new Promise(r => setTimeout(r, ms));
    const h = Math.max(document.body.scrollHeight, document.documentElement.scrollHeight);
    for (let y = 0; y <= h; y += 400) { window.scrollTo(0, y); await nap(50); }
    window.scrollTo(0, 0);
    // 触发 ECharts 等基于 window resize 的图表重新布局/绘制
    window.dispatchEvent(new Event('resize'));
  });
}
// 做两轮“撑开 + 滚动 + 等待”，让晚加载的表格/异步数据/图表都稳定后再截，避免截断或空白图
async function expandForFullCapture(page) {
  await injectExpandCss(page);
  await scrollThrough(page);
  await sleep(900);          // 等异步表格/数据落地 + 图表首绘
  await injectExpandCss(page); // 内容变高后再撑一次
  await scrollThrough(page);
  await sleep(900);          // 等重排 + 图表 resize 重绘稳定
}

(async () => {
  const browser = await puppeteer.launch({
    headless: 'new',
    args: ['--no-sandbox', '--disable-gpu', '--disable-dev-shm-usage', '--hide-scrollbars'],
  });
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 920, deviceScaleFactor: 1.5 }); // 加宽，避免宽表格的右侧列（如预警“操作”列）被横向裁掉

  // 确保角色为 SystemAdmin（用户操作审计等页面需要）
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => {
    localStorage.setItem('spm.role', 'SystemAdmin');
    localStorage.setItem('spm.actor', 'CONTOSO\\svc-monitoring');
  });

  // 取一个 Site 详情 id
  let siteId = null;
  try {
    siteId = await page.evaluate(async () => {
      const r = await fetch('/api/dashboard/sites?page=1&pageSize=1', { headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' } });
      const j = await r.json();
      return j.items && j.items[0] ? j.items[0].id : null;
    });
  } catch {}

  // 取一个已归档项 id 用于还原页演示
  let archivedId = null;
  try {
    archivedId = await page.evaluate(async () => {
      const r = await fetch('/api/archive/items?status=Archived', { headers: { 'X-User': 'CONTOSO\\svc-monitoring', 'X-Role': 'SystemAdmin' } });
      const j = await r.json();
      return j.items && j.items[0] ? j.items[0].archiveId : null;
    });
  } catch {}

  for (const [route, file] of pages) {
    let hash = route;
    if (route === '__site_detail__') {
      if (!siteId) { console.log('skip site-detail (no id)'); continue; }
      hash = '/sites/' + siteId;
    } else if (route === '__restore__') {
      hash = '/restore' + (archivedId ? '?archiveId=' + encodeURIComponent(archivedId) : '');
    }
    const url = base + '/#' + hash;
    await page.goto(url, { waitUntil: 'networkidle2', timeout: 30000 }).catch(() => {});
    await sleep(2800); // 等数据加载 + ECharts 渲染
    await expandForFullCapture(page); // 撑开滚动容器，确保截全
    const out = path.join(outDir, file);
    await page.screenshot({ path: out, fullPage: true });
    const st = fs.statSync(out);
    const dim = await page.evaluate(() => ({ w: document.documentElement.scrollWidth, h: Math.max(document.body.scrollHeight, document.documentElement.scrollHeight) }));
    console.log(`OK ${file}  ${(st.size / 1024).toFixed(1)} KB  doc=${dim.w}x${dim.h}  <- ${hash}`);
  }

  // —— 单独截归档页的两个配置弹窗（只截弹窗元素，干净裁剪）——
  // 每次先 reload 清空上一弹窗状态，避免两个弹窗叠加导致截错。
  async function captureDialog(btnText, file, label) {
    try {
      await page.goto(base + '/#/archive', { waitUntil: 'networkidle2', timeout: 30000 }).catch(() => {});
      await page.reload({ waitUntil: 'networkidle2' }).catch(() => {});
      await sleep(2200);
      const clicked = await page.evaluate((t) => {
        const b = [...document.querySelectorAll('button')].find(x => (x.textContent || '').includes(t));
        if (b) { b.click(); return true; }
        return false;
      }, btnText);
      if (!clicked) { console.log(`skip ${file} (button not found)`); return; }
      await sleep(900); // 等弹窗动画 + 表单渲染
      const dialog = await page.$('.el-dialog');
      const out = path.join(outDir, file);
      if (dialog) await dialog.screenshot({ path: out });
      else await page.screenshot({ path: out }); // 兜底：整屏
      console.log(`OK ${file}  ${(fs.statSync(out).size / 1024).toFixed(1)} KB  <- ${label}`);
    } catch (e) { console.log(`${file} ERR ${e.message}`); }
  }
  await captureDialog('新建归档策略', 'archive-policy-dialog.png', '归档策略配置弹窗');
  await captureDialog('编辑存储设置', 'archive-storage-settings.png', '存储设置弹窗');

  await browser.close();
  console.log('DONE -> ' + outDir);
})().catch(e => { console.error('ERR', e.message); process.exit(1); });
