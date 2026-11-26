import { createRequire } from "node:module"; import path from "node:path";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = path.join(repo, "docs", "prd-archive-agent", "images", "archive-docpreview-e2e");
const ID = "ARC-20260920-4512998e64", NAME = "功能介绍.docx";
const spFile = "http://192.0.2.3/sites/ArchTest01/Shared%20Documents/dp-demo/" + encodeURIComponent(NAME);
const centerOpen = `http://192.0.2.3:5000/api/archive/open/${ID}/` + encodeURIComponent(NAME);
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport: { width: 1440, height: 900 } });
async function probe(url, shot, label) {
  const page = await browser.newPage();
  await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
  const seen = [];
  page.on("response", r => { if (r.url().includes("dp-demo") || r.url().includes(":5000") || r.url().includes(":8080")) seen.push(`${r.status()} ${r.headers()["content-type"]||""} ${r.url().slice(0,110)}`); });
  try { await page.goto(url, { waitUntil: "domcontentloaded", timeout: 60000 }); } catch (e) { seen.push("goto:" + e.message.slice(0, 70)); }
  await new Promise(r => setTimeout(r, 2500));
  let info = {};
  try {
    info = await page.evaluate(async (u) => {
      const r = await fetch(u, { credentials: "include" });
      const b = new Uint8Array(await r.arrayBuffer());
      return { status: r.status, type: r.headers.get("content-type"), len: b.length, magic: Array.from(b.slice(0,2)).map(x=>x.toString(16)).join(" ") };
    }, url);
  } catch (e) { info = { err: e.message.slice(0, 80) }; }
  console.log(`${label}: fetch → ${JSON.stringify(info)}`);
  console.log(`  responses: ${[...new Set(seen)].slice(0,4).join(" | ")}`);
  await page.screenshot({ path: path.join(OUT, shot) });
  await page.close();
}
await probe(spFile, "14-sp-placeholder-path.png", "A) SP 原位置(占位路径)");
await probe(centerOpen, "15-center-open-page.png", "B) 管理中心在线打开页");
await browser.close();
