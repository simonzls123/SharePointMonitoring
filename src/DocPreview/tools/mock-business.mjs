/**
 * 模拟"业务系统的文件接口"（DocPreview 联调/真机测试用）。
 *
 *   GET  /files/{name}          → 返回文件字节（带 Content-Length，可选鉴权头校验）
 *   PUT  /files/{name}          → 接收写回（PRD §9 的 writeUrl），记录 X-End-User / X-Base-Sha256
 *   GET  /__log                 → 返回本次运行的请求日志（便于自动断言）
 *   GET  /__health              → { ok: true }
 *
 * 用法：node mock-business.mjs <rootDir> <port> [expectToken]
 *   expectToken 非空时，要求请求带 Authorization: Bearer <expectToken>
 */
import http from 'node:http'
import fs from 'node:fs'
import path from 'node:path'

const root = path.resolve(process.argv[2] || '.')
const port = Number(process.argv[3] || 5199)
const expectToken = process.argv[4] || ''
const log = []

function record(entry) {
  log.push({ ts: new Date().toISOString(), ...entry })
  console.log(`[mock-business] ${entry.method} ${entry.path} → ${entry.status}` +
    (entry.user ? ` user=${entry.user}` : '') + (entry.size ? ` ${entry.size}B` : ''))
}

function safePath(urlPath) {
  const rel = decodeURIComponent(urlPath.replace(/^\/files\//, ''))
  const full = path.resolve(root, rel)
  return full.startsWith(root) ? full : null
}

const server = http.createServer((req, res) => {
  const url = new URL(req.url, `http://${req.headers.host}`)
  const pathname = url.pathname

  if (pathname === '/__log') {
    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify(log))
    return
  }
  if (pathname === '/__health') {
    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify({ ok: true, files: log.length }))
    return
  }

  if (expectToken) {
    const auth = req.headers['authorization'] || ''
    if (auth !== `Bearer ${expectToken}`) {
      record({ method: req.method, path: pathname, status: 401 })
      res.writeHead(401, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ error: 'unauthorized' }))
      return
    }
  }

  if (pathname.startsWith('/files/')) {
    const file = safePath(pathname)
    if (!file) {
      res.writeHead(403).end('forbidden')
      return
    }
    if (req.method === 'GET' || req.method === 'HEAD') {
      fs.stat(file, (err, stat) => {
        if (err) {
          record({ method: req.method, path: pathname, status: 404 })
          res.writeHead(404, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'not_found' }))
          return
        }
        record({ method: req.method, path: pathname, status: 200, size: stat.size })
        res.writeHead(200, {
          'Content-Type': 'application/octet-stream',
          'Content-Length': stat.size
        })
        if (req.method === 'HEAD') return res.end()
        fs.createReadStream(file).pipe(res)
      })
      return
    }

    if (req.method === 'PUT') {
      const chunks = []
      req.on('data', (c) => chunks.push(c))
      req.on('end', () => {
        const body = Buffer.concat(chunks)
        fs.mkdir(path.dirname(file), { recursive: true }, () => {
          fs.writeFile(file, body, (err) => {
            const status = err ? 500 : 200
            record({
              method: 'PUT',
              path: pathname,
              status,
              size: body.length,
              user: req.headers['x-end-user'] || '',
              baseSha256: req.headers['x-base-sha256'] || ''
            })
            res.writeHead(status, { 'Content-Type': 'application/json' })
            res.end(JSON.stringify(err ? { error: 'write_failed' } : { ok: true, size: body.length }))
          })
        })
      })
      return
    }
  }

  record({ method: req.method, path: pathname, status: 404 })
  res.writeHead(404, { 'Content-Type': 'application/json' })
  res.end(JSON.stringify({ error: 'not_found' }))
})

server.listen(port, '0.0.0.0', () => {
  console.log(`[mock-business] root=${root} port=${port}${expectToken ? ' token=on' : ''}`)
})
