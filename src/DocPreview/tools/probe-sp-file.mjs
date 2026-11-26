import { createRequire } from "node:module"; import path from "node:path";
const require = createRequire(import.meta.url);
const repo = path.resolve(new URL(".", import.meta.url).pathname.slice(1), "..", "..", "..");
const puppeteer = require(path.join(repo, "tools", "shot", "node_modules", "puppeteer"));
const fileUrl = process.argv[2];
const browser = await puppeteer.launch({ executablePath: "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", args: ["--no-sandbox"], defaultViewport: { width: 1200, height: 800 } });
const page = await browser.newPage();
await page.authenticate({ username: "CONTOSO\\svc-monitoring", password: "REPLACE_WITH_SECRET" });
await page.goto("http://192.0.2.3/sites/ArchTest01/", { waitUntil: "domcontentloaded" }).catch(() => {});
const out = await page.evaluate(async (u) => {
  const r = await fetch(u, { credentials: "include" });
  const buf = await r.arrayBuffer();
  const bytes = new Uint8Array(buf);
  const head = Array.from(bytes.slice(0, 64)).map(b => b.toString(16).padStart(2, "0")).join(" ");
  let text = "";
  try { text = new TextDecoder("utf-8").decode(bytes.slice(0, 400)); } catch {}
  return { status: r.status, type: r.headers.get("content-type"), len: bytes.length, head, text, disp: r.headers.get("content-disposition"), loc: r.headers.get("location") };
}, fileUrl);
console.log(JSON.stringify(out, null, 1).slice(0, 1600));
await browser.close();
