import { createRequire } from "node:module"; import path from "node:path"; import fs from "node:fs";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const OUT = "docs/prd-archive-agent/images/archive-docpreview-e2e";
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport: { width: 1600, height: 1000 } });
const page = await browser.newPage();
await page.setExtraHTTPHeaders({ "X-User": "CONTOSO\\svc-monitoring", "X-Role": "SystemAdmin" });
await page.goto("http://192.0.2.3:5000/#/archive", { waitUntil: "domcontentloaded" });
await new Promise(r => setTimeout(r, 8000));
// 切到"归档项"标签
try {
  const tabs = await page.$$("div[role=tab], .el-tabs__item");
  for (const t of tabs) { const txt = await (await t.getProperty("textContent")).jsonValue(); if (txt && txt.includes("归档项")) { await t.click(); break; } }
} catch {}
await new Promise(r => setTimeout(r, 4000));
await page.screenshot({ path: path.join(OUT, "08-archive-ui-buttons.png") });
const info = await page.evaluate(() => ({ title: document.title, hasDocPreviewBtn: document.body.innerText.includes("DocPreview"), hasEditBtn: document.body.innerText.includes("编辑"), text: document.body.innerText.slice(0, 300) }));
console.log(JSON.stringify(info));
await browser.close();
