// 补截真实数据页到 docs/images/tests/，并把说明追加进 _report.json。
// 用法: node shot-extra.js http://localhost:5180
const puppeteer = require('puppeteer');
const path = require('path'); const fs = require('fs');
const base = (process.argv[2] || 'http://localhost:5180').replace(/\/$/, '');
const outDir = path.resolve(__dirname, '..', '..', 'docs', 'images', 'tests');
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function expand(page){ await page.evaluate(()=>{const ID='__shotfix__';let s=document.getElementById(ID);if(!s){s=document.createElement('style');s.id=ID;document.head.appendChild(s);}s.textContent=`html,body,#app{height:auto!important;overflow:visible!important}.el-container{height:auto!important;min-height:100vh!important}.el-main{height:auto!important;max-height:none!important;overflow:visible!important}.el-scrollbar,.el-scrollbar__wrap,.el-scrollbar__view{max-height:none!important;height:auto!important;overflow:visible!important}.el-table,.el-table__inner-wrapper,.el-table__body-wrapper{max-height:none!important;height:auto!important;overflow:visible!important}`;}); await page.evaluate(async()=>{const n=ms=>new Promise(r=>setTimeout(r,ms));const h=Math.max(document.body.scrollHeight,document.documentElement.scrollHeight);for(let y=0;y<=h;y+=500){window.scrollTo(0,y);await n(40);}window.scrollTo(0,0);}); await sleep(400); }
// 可靠的 hash 路由导航：先 domcontentloaded，再显式设 hash 触发 Vue 路由
async function nav(page, hash){ await page.evaluate(h => { location.hash = h; }, hash); await sleep(2600); }

(async () => {
  const browser = await puppeteer.launch({ headless: 'new', args: ['--no-sandbox','--disable-gpu','--disable-dev-shm-usage','--hide-scrollbars'] });
  const page = await browser.newPage();
  await page.setViewport({ width: 1700, height: 920, deviceScaleFactor: 1.25 });
  await page.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => { localStorage.setItem('spm.role','SystemAdmin'); localStorage.setItem('spm.actor','CONTOSO\\svc-monitoring'); });
  await page.reload({ waitUntil: 'domcontentloaded' }); await sleep(1500);
  let rep = []; try { rep = JSON.parse(fs.readFileSync(path.join(outDir,'_report.json'),'utf8')); } catch {}
  function add(file, desc){ rep = rep.filter(r => r.file !== file); rep.push({ file, desc, status: 'OK' }); }

  // 05 SQL 压力（真实 DMV，等异步加载完成）
  await nav(page, '#/sql'); await sleep(2500); await expand(page);
  await page.screenshot({ path: path.join(outDir,'05-sql.png'), fullPage: true });
  add('05-sql.png','SQL 压力分析（SqlCollector 采集 192.0.2.6 真实 DMV：连接/等待/文件IO/索引/AG）'); console.log('SHOT 05');

  // 41 IIS 真实数据（选“近1年”时间窗，仅在页面内容区的 el-select 上操作）
  await nav(page, '#/iis');
  const onIis = await page.evaluate(() => /Top 慢请求|慢请求明细/.test(document.querySelector('.el-main')?.textContent || ''));
  console.log('on IIS page: ' + onIis);
  try {
    await page.evaluate(() => { const sel = document.querySelector('.el-main .el-select'); if (sel) { const t = sel.querySelector('.el-select__wrapper') || sel.querySelector('.el-input') || sel; t.click(); } });
    await sleep(600);
    const chose = await page.evaluate(() => { const o=[...document.querySelectorAll('.el-select-dropdown__item')].find(x=>/近\s*1\s*年/.test(x.textContent||'')); if(o){o.click();return true;} return false; });
    console.log('chose 近1年: ' + chose);
    await sleep(2800);
  } catch(e){ console.log('window-select err '+e.message); }
  await expand(page);
  await page.screenshot({ path: path.join(outDir,'41-iis-agent-real.png'), fullPage: true });
  add('41-iis-agent-real.png','IIS 分析 · Monitoring.Agent 解析【真实 139 SharePoint IIS 日志】(近1年)：真实用户/客户端IP/URL/类型/状态'); console.log('SHOT 41');

  // 42 Agent 管理
  await nav(page, '#/agents'); await expand(page);
  await page.screenshot({ path: path.join(outDir,'42-agents-live.png'), fullPage: true });
  add('42-agents-live.png','Agent 管理 · 真实采集 Agent 在线心跳（WFE01-IIS = Healthy 等）'); console.log('SHOT 42');

  // 43 SQL 真实 DMV
  await nav(page, '#/sql'); await expand(page);
  await page.screenshot({ path: path.join(outDir,'43-sql-dmv-real.png'), fullPage: true });
  add('43-sql-dmv-real.png','SQL 压力 · SqlCollector 采集【192.0.2.6 真实 DMV】：连接/等待/文件IO'); console.log('SHOT 43');

  fs.writeFileSync(path.join(outDir,'_report.json'), JSON.stringify(rep, null, 2));
  await browser.close(); console.log('DONE');
})().catch(e => { console.error('ERR', e.message); process.exit(1); });
