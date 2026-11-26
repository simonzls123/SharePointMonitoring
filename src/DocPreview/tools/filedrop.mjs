/**
 * 极简 HTTP 文件投放服务（部署/取证的快速通道）。
 *
 * 背景（实测）：本机 ↔ 192.0.2.3 的 **SMB 只有 ~0.5MB/s 且会卡死**，
 * 而同一条链路 **HTTP 有 39MB/s**。所以所有产物传输都改走 HTTP。
 *
 *   PUT  /put/{relpath}   → 写入 <root>/{relpath}（自动建目录）
 *   GET  /get/{relpath}   → 下载
 *   GET  /list            → { files: [{path,size,mtime}] }
 *   POST /mkzip?name=x&paths=a,b → 把若干文件/目录打包成 zip 放到 /get/x.zip（可选，便于回收目录）
 *   GET  /health          → { ok:true, root }
 *
 * 用法：node filedrop.mjs <root> <port>
 */
import http from 'node:http'
import fs from 'node:fs'
import path from 'node:path'

const ROOT = path.resolve(process.argv[2] || '.')
const PORT = Number(process.argv[3] || 5300)
fs.mkdirSync(ROOT, { recursive: true })

function safe(rel) {
  const full = path.resolve(ROOT, decodeURIComponent(rel || '').replace(/^\/+/, ''))
  return full === ROOT || full.startsWith(ROOT + path.sep) ? full : null
}

function walk(dir, base = '') {
  const out = []
  for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
    const rel = base ? base + '/' + entry.name : entry.name
    const full = path.join(dir, entry.name)
    if (entry.isDirectory()) out.push(...walk(full, rel))
    else {
      const st = fs.statSync(full)
      out.push({ path: rel, size: st.size, mtime: st.mtimeMs })
    }
  }
  return out
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url, `http://${req.headers.host}`)
  const p = url.pathname

  if (p === '/health') {
    res.writeHead(200, { 'Content-Type': 'application/json' })
    return res.end(JSON.stringify({ ok: true, root: ROOT, at: new Date().toISOString() }))
  }

  if (p === '/list') {
    try {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      return res.end(JSON.stringify({ root: ROOT, files: walk(ROOT) }))
    } catch (e) {
      res.writeHead(500).end(String(e.message))
      return
    }
  }

  if (p.startsWith('/put/') && (req.method === 'PUT' || req.method === 'POST')) {
    const target = safe(p.slice(5))
    if (!target) { res.writeHead(403).end('forbidden'); return }
    fs.mkdirSync(path.dirname(target), { recursive: true })
    const tmp = target + '.part'
    const ws = fs.createWriteStream(tmp)
    let size = 0
    req.on('data', (c) => { size += c.length })
    req.pipe(ws)
    ws.on('finish', () => {
      try { fs.renameSync(tmp, target) } catch (e) { res.writeHead(500).end(String(e.message)); return }
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ ok: true, path: p.slice(5), size }))
    })
    ws.on('error', (e) => { res.writeHead(500).end(String(e.message)) })
    return
  }

  if (p.startsWith('/get/')) {
    const target = safe(p.slice(5))
    if (!target || !fs.existsSync(target)) { res.writeHead(404).end('not found'); return }
    const st = fs.statSync(target)
    res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': st.size })
    fs.createReadStream(target).pipe(res)
    return
  }

  // 目录打包成 zip：POST /mkzip?name=shots.zip  body = JSON ["a/b","c"]（相对 ROOT）
  if (p === '/mkzip' && req.method === 'POST') {
    const chunks = []
    req.on('data', (c) => chunks.push(c))
    req.on('end', async () => {
      try {
        const name = (url.searchParams.get('name') || 'bundle.zip').replace(/[^\w.\-]/g, '_')
        const { default: JSZip } = await import('jszip').catch(() => ({ default: null }))
        if (!JSZip) { res.writeHead(501).end('jszip 未安装'); return }
        const zip = new JSZip()
        const paths = JSON.parse(Buffer.concat(chunks).toString('utf8') || '[]')
        for (const rel of paths) {
          const full = safe(rel)
          if (!full || !fs.existsSync(full)) continue
          if (fs.statSync(full).isDirectory()) {
            for (const f of walk(full, rel)) zip.file(f.path, fs.readFileSync(path.join(ROOT, f.path)))
          } else zip.file(rel, fs.readFileSync(full))
        }
        const buf = await zip.generateAsync({ type: 'nodebuffer', compression: 'STORE' })
        fs.writeFileSync(path.join(ROOT, name), buf)
        res.writeHead(200, { 'Content-Type': 'application/json' })
        res.end(JSON.stringify({ ok: true, name, size: buf.length }))
      } catch (e) { res.writeHead(500).end(String(e.message)) }
    })
    return
  }

  res.writeHead(404).end('not found')
})

server.listen(PORT, '0.0.0.0', () => console.log(`filedrop root=${ROOT} port=${PORT}`))
