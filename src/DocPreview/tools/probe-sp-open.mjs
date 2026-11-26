import { createRequire } from "node:module"; import path from "node:path";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const url = process.argv[2];
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport: { width: 1440, height: 900 } });
const page = await browser.newPage();
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
const chain = [];
page.on("response", async (r) => {
  const u = r.url();
  if (r.status() >= 300 || u.includes("e2e-r13") || u.includes(":5000") || u.includes(":8080")) chain.push(`${r.status()} ${u.slice(0, 160)}`);
});
page.on("framenavigated", (f) => { if (f === page.mainFrame()) chain.push("NAV " + f.url().slice(0, 160)); });
try { await page.goto(url, { waitUntil: "domcontentloaded", timeout: 60000 }); } catch (e) { chain.push("goto ERR " + e.message.slice(0, 120)); }
await new Promise(r => setTimeout(r, 4000));
const info = await page.evaluate(() => ({ title: document.title, url: location.href, bodyStart: document.body.innerText.slice(0, 200) })).catch(() => ({}));
console.log("最终 URL:", info.url);
console.log("标题:", info.title);
console.log("正文前 200:", (info.bodyStart || "").replace(/\n/g, " | "));
console.log("--- 请求链 ---");
console.log([...new Set(chain)].slice(0, 18).join("\n"));
await page.screenshot({ path: path.join(repo, "output", "sp-open-probe.png") });
await browser.close();
