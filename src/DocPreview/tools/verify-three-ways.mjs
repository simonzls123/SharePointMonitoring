import { createRequire } from "node:module"; import path from "node:path";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = path.join(repo, "docs", "prd-archive-agent", "images", "archive-docpreview-e2e");
const spUrl = "http://192.0.2.3/sites/ArchTest01/Shared%20Documents/e2e-r13/" + encodeURIComponent("功能介绍.docx");
const viewer = process.argv[2];
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport: { width: 1440, height: 900 } });
const page = await browser.newPage();
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
const seen = [];
page.on("response", r => { if (r.url().includes("功能介绍") || r.url().includes("/s/") || r.url().includes(":8080")) seen.push(`${r.status()} ${r.headers()["content-type"] || ""} ${r.url().slice(0, 120)}`); });
// A) SP 端
try { await page.goto(spUrl, { waitUntil: "domcontentloaded", timeout: 45000 }); } catch (e) { seen.push("SP goto: " + e.message.slice(0, 90)); }
await new Promise(r => setTimeout(r, 3000));
console.log("A) SP 端最终 URL:", page.url().slice(0, 140));
console.log("A) 相关响应:\n  " + [...new Set(seen)].slice(0, 6).join("\n  "));
await page.screenshot({ path: path.join(OUT, "12-sp-docx-open.png") });
// B) DocPreview viewer
if (viewer) {
  await page.goto(viewer, { waitUntil: "domcontentloaded", timeout: 60000 });
  await page.waitForSelector("#host canvas", { timeout: 120000 }).catch(() => {});
  await new Promise(r => setTimeout(r, 2500));
  const st = await page.evaluate(() => ({ badges: (document.getElementById("badges")||{}).innerText || "", canvas: !!document.querySelector("#host canvas") }));
  console.log("B) DocPreview:", JSON.stringify(st));
  await page.screenshot({ path: path.join(OUT, "13-docpreview-viewer.png") });
}
await browser.close();
