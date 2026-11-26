/**
 * DocPreview 前端构建（无打包器：浏览器原生 ES Module + 直接拷贝厂商 dist）。
 *
 * 为什么不引入 Vite/Webpack：
 *   · @silurus/ooxml 与 @casualoffice/docs 都已经发布了**可直接被浏览器加载的 ESM dist**
 *     （含相对 chunk 与 wasm），不需要打包；
 *   · 少一个构建工具 = 部署更简单、构建更快、排障更容易（PRD 的"独立服务、部署简单"）。
 *
 * 产出：src/DocPreview/wwwroot/vendor/  （发布时会一起进 publish 目录）
 */
import { cp, mkdir, readFile, writeFile, access } from 'node:fs/promises'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const here = path.dirname(fileURLToPath(import.meta.url))
const project = path.resolve(here, '..')
const outRoot = path.join(project, 'wwwroot', 'vendor')
const modules = path.join(here, 'node_modules')

async function exists(p) {
  try { await access(p); return true } catch { return false }
}

async function dirSize(dir) {
  const { readdir, stat } = await import('node:fs/promises')
  let total = 0
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) total += await dirSize(full)
    else total += (await stat(full)).size
  }
  return total
}

async function copyOoxml() {
  const src = path.join(modules, '@silurus', 'ooxml', 'dist')
  const dst = path.join(outRoot, 'ooxml')
  await mkdir(dst, { recursive: true })
  for (const entry of await readdirWithTypes(src)) {
    if (entry.name === 'types') continue            // 只发布运行时产物，types 不占带宽
    await cp(path.join(src, entry.name), path.join(dst, entry.name), { recursive: true })
  }
  console.log(`  ooxml  → ${path.relative(project, dst)}`)
}

async function copyCasual() {
  const dist = path.join(modules, '@casualoffice', 'docs', 'dist')
  const embedSrc = path.join(dist, 'embed')
  const embedDst = path.join(outRoot, 'casual', 'embed')
  await mkdir(embedDst, { recursive: true })
  await cp(embedSrc, embedDst, { recursive: true })

  // 官方 embed.html 里写的是 './embed-runtime.js'，但包内只发布了 .mjs —— 修正引用
  const htmlPath = path.join(embedDst, 'embed.html')
  const html = await readFile(htmlPath, 'utf8')
  await writeFile(htmlPath, html.replace('./embed-runtime.js', './embed-runtime.mjs'), 'utf8')

  // CSS 里引用 ../fonts/*.woff2
  await cp(path.join(dist, 'fonts'), path.join(outRoot, 'casual', 'fonts'), { recursive: true })
  console.log(`  casual → ${path.relative(project, path.join(outRoot, 'casual'))}`)
}

async function readdirWithTypes(dir) {
  const { readdir } = await import('node:fs/promises')
  return readdir(dir, { withFileTypes: true })
}

async function main() {
  console.log('DocPreview 前端构建')
  for (const [name, dir] of [['@silurus/ooxml', path.join(modules, '@silurus', 'ooxml')],
                             ['@casualoffice/docs', path.join(modules, '@casualoffice', 'docs')]]) {
    if (!(await exists(dir))) {
      console.error(`缺少依赖 ${name}，请先在 src/DocPreview/web 下执行 npm install`)
      process.exit(1)
    }
  }
  await mkdir(outRoot, { recursive: true })
  await copyOoxml()
  await copyCasual()
  const mb = (await dirSize(outRoot)) / 1048576
  console.log(`完成：${path.relative(project, outRoot)}（${mb.toFixed(1)} MB）`)
}

main().catch(e => { console.error(e); process.exit(1) })
