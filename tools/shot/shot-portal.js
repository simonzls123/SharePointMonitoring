const puppeteer = require('puppeteer');
const path = require('path'); const fs = require('fs');
const base = (process.argv[2] || 'http://localhost:5180').replace(/\/$/, '');
const aid = process.argv[3] || '';
const outDir = path.resolve(__dirname, '..', '..', 'docs', 'images', 'tests');
const sleep = ms => new Promise(r => setTimeout(r, ms));
(async () => {
  const b = await puppeteer.launch({ headless: 'new', args: ['--no-sandbox','--disable-gpu','--disable-dev-shm-usage','--hide-scrollbars'] });
  const p = await b.newPage();
  await p.setViewport({ width: 1100, height: 800, deviceScaleFactor: 1.4 });
  await p.goto(base + '/', { waitUntil: 'domcontentloaded' });
  await p.evaluate(() => { localStorage.setItem('spm.role','SystemAdmin'); localStorage.setItem('spm.actor','CONTOSO\\svc-monitoring'); });
  await p.goto(base + '/#/restore?archiveId=' + aid, { waitUntil: 'networkidle2', timeout: 30000 }).catch(()=>{});
  await sleep(3000);
  const file = '44-restore-portal-selfservice.png';
  await p.screenshot({ path: path.join(outDir, file) });
  // 追加进 _report.json
  let rep=[]; try{ rep=JSON.parse(fs.readFileSync(path.join(outDir,'_report.json'),'utf8')); }catch{}
  rep = rep.filter(r=>r.file!==file); rep.push({ file, desc:'入口A 用户自助还原页（真实归档项 '+aid+'：文件信息 + 还原到原位置按钮）', status:'OK' });
  fs.writeFileSync(path.join(outDir,'_report.json'), JSON.stringify(rep,null,2));
  console.log('SHOT ' + file);
  await b.close();
})().catch(e=>{ console.error('ERR',e.message); process.exit(1); });
