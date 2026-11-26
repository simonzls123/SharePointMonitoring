import http from 'node:http'
import fs from 'node:fs'
import path from 'node:path'

const root = path.resolve(process.argv[2] || 'out')
const port = Number(process.argv[3] || 3000)
const prefix = (process.argv[4] || '/office').replace(/\/$/, '')
const types = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.mjs': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.txt': 'text/plain; charset=utf-8',
  '.wasm': 'application/wasm',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.ico': 'image/x-icon',
  '.woff': 'font/woff',
  '.woff2': 'font/woff2',
  '.ttf': 'font/ttf',
  '.bin': 'application/octet-stream',
}

function resolveFile(pathname) {
  if (prefix && !pathname.startsWith(prefix + '/')) return null
  const clean = decodeURIComponent(pathname.slice(prefix ? prefix.length + 1 : 1))
  const direct = path.resolve(root, clean)
  if (!direct.startsWith(root + path.sep)) return null
  if (fs.existsSync(direct) && fs.statSync(direct).isFile()) return direct
  if (fs.existsSync(direct + '.html')) return direct + '.html'
  const index = path.join(direct, 'index.html')
  if (fs.existsSync(index)) return index
  return null
}

http.createServer((req, res) => {
  const url = new URL(req.url, 'http://localhost')
  const file = resolveFile(url.pathname)
  if (!file) {
    res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' })
    res.end('404')
    return
  }

  const headers = {
    'Content-Type': types[path.extname(file).toLowerCase()] || 'application/octet-stream',
    'Cache-Control': 'no-cache',
  }
  if (url.pathname.startsWith(prefix + '/x2t/') || url.pathname.startsWith(prefix + '/_next/static/')) {
    headers['Cache-Control'] = 'public, max-age=31536000, immutable'
  }
  if (url.pathname.startsWith(prefix + '/local-office/')) {
    headers['Cache-Control'] = 'public, max-age=31536000, immutable'
  }
  res.writeHead(200, headers)
  fs.createReadStream(file).pipe(res)
}).listen(port, '127.0.0.1', () => {
  console.log(`serving ${root} at ${prefix} on http://127.0.0.1:${port}`)
})
