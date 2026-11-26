/**
 * 用 HTTP 把本地目录同步到目标机上的 filedrop 服务（替代卡死的 SMB robocopy）。
 *
 * 用法：node http-put.mjs <localDir> <baseUrl> <remotePrefix> [concurrency]
 * 例：  node http-put.mjs output/center-stage http://192.0.2.3:5300 center-stage 8
 */
import fs from 'node:fs'
import path from 'node:path'

const args = process.argv.slice(2).filter((a) => !a.startsWith('--exclude='))
const excludes = process.argv.slice(2).filter((a) => a.startsWith('--exclude=')).map((a) => a.slice('--exclude='.length))
const [localDir, baseUrl, remotePrefix = '', concArg] = args
if (!localDir || !baseUrl) { console.error('用法：node http-put.mjs <localDir> <baseUrl> <remotePrefix> [concurrency]'); process.exit(2) }
const concurrency = Number(concArg || 8)
const root = path.resolve(localDir)
const base = baseUrl.replace(/\/$/, '')

const files = []
;(function walk(dir, baseRel) {
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const rel = baseRel ? baseRel + '/' + e.name : e.name
    const full = path.join(dir, e.name)
    if (excludes.some((x) => rel.startsWith(x) || rel.includes('/' + x))) continue
    if (e.isDirectory()) walk(full, rel)
    else files.push({ full, rel, size: fs.statSync(full).size })
  }
})(root, '')

const total = files.reduce((n, f) => n + f.size, 0)
console.log(`上传 ${files.length} 个文件 / ${(total / 1048576).toFixed(1)} MB → ${base}/${remotePrefix}`)

let done = 0, bytes = 0, failed = 0
const started = Date.now()

async function worker(queue) {
  for (;;) {
    const item = queue.shift()
    if (!item) return
    const target = (remotePrefix ? remotePrefix.replace(/^\/|\/$/g, '') + '/' : '') + item.rel
    const url = `${base}/put/${target.split('/').map(encodeURIComponent).join('/')}`
    try {
      const body = fs.readFileSync(item.full)
      const r = await fetch(url, { method: 'PUT', body, headers: { 'Content-Type': 'application/octet-stream' } })
      if (!r.ok) throw new Error('HTTP ' + r.status)
      done++; bytes += item.size
      if (done % 25 === 0 || done === files.length) {
        const mbps = (bytes / 1048576) / ((Date.now() - started) / 1000)
        console.log(`  ${done}/${files.length}  ${(bytes / 1048576).toFixed(1)} MB  ${mbps.toFixed(1)} MB/s`)
      }
    } catch (e) {
      failed++
      console.error(`  失败 ${item.rel}: ${e.message}`)
    }
  }
}

const queue = [...files]
await Promise.all(Array.from({ length: Math.max(1, concurrency) }, () => worker(queue)))
const secs = (Date.now() - started) / 1000
console.log(`完成：${done}/${files.length} 个，失败 ${failed}，用时 ${secs.toFixed(1)}s，平均 ${((bytes / 1048576) / secs).toFixed(1)} MB/s`)
if (failed) process.exit(1)
