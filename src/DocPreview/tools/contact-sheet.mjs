import { createRequire } from "node:module"; import fs from "node:fs"; import path from "node:path";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const DIR = process.argv[2]; const OUT = process.argv[3];
const COLS = Number(process.argv[4] || 4);
const files = [];
for (const sc of fs.readdirSync(DIR, { withFileTypes: true }).filter(d => d.isDirectory()).sort((a,b)=>a.name.localeCompare(b.name))) {
  for (const f of fs.readdirSync(path.join(DIR, sc.name)).filter(f => f.endsWith(".png")).sort()) files.push([sc.name, f]);
}
// 内嵌 base64，避免 file:// 图片被安全策略挡住
const cells = files.map(([s,f]) => {
  const b64 = fs.readFileSync(path.join(DIR,s,f)).toString("base64");
  return `<div><div style="color:#8ff;padding:2px 4px;font:11px monospace">${s.replace(/^S\d+-/,"")}/${f.replace(".png","")}</div><img src="data:image/png;base64,${b64}" style="width:100%;display:block;border:1px solid #555"></div>`;
}).join("");
const html = `<html><body style="margin:0;background:#111"><div style="display:grid;grid-template-columns:repeat(${COLS},1fr);gap:6px;padding:8px">${cells}</div></body></html>`;
const tmp = path.join(repo, "output", "contact-sheet.html"); fs.writeFileSync(tmp, html);
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport:{width:2000,height:1200,deviceScaleFactor:0.55} });
const page = await browser.newPage();
await page.goto("file:///" + tmp.replace(/\\/g,"/"), { waitUntil: "load" });
await new Promise(r=>setTimeout(r,1500));
await page.screenshot({ path: OUT, fullPage: true });
await browser.close();
console.log("contact sheet →", OUT, files.length, "shots");
