// 把 @silurus/ooxml 的 Rust/WASM 解析器拷到 public/ooxml/，由 Vite 原样发布到 dist/ooxml/。
// 原因：该包以真实 .wasm 资产随包发布，不同打包器/版本的资产重写行为不一致
// （官方说明 Vite 7 dev 需要 optimizeDeps.exclude；我们额外用显式 wasmUrl 指向自己的路径，最稳）。
// 产物是派生文件，不进仓库；每次 build 自动刷新。
import fs from 'node:fs'
import path from 'node:path'

const root = path.resolve(import.meta.dirname, '..')
const srcDir = path.join(root, 'node_modules', '@silurus', 'ooxml', 'dist')
const dstDir = path.join(root, 'public', 'ooxml')
const files = ['docx_parser_bg.wasm', 'xlsx_parser_bg.wasm', 'pptx_parser_bg.wasm']

fs.mkdirSync(dstDir, { recursive: true })
let copied = 0
for (const f of files) {
  const src = path.join(srcDir, f)
  if (!fs.existsSync(src)) { console.warn(`[ooxml] 缺少 ${f}（先 npm install）`); continue }
  fs.copyFileSync(src, path.join(dstDir, f))
  copied++
}
console.log(`[ooxml] wasm 已就绪：${copied}/${files.length} → ${path.relative(root, dstDir)}`)
