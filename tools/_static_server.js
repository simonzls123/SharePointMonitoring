// 静态文件服务 + POST 回传接收（PRD V1.1 M5 远程金丝雀）：node _static_server.js <rootDir> <port>
const http = require('http');
const fs = require('fs');
const path = require('path');
const root = path.resolve(process.argv[2]);
const port = parseInt(process.argv[3], 10);
// 路径穿越防护：解析后必须仍在 root 内
function safePath(url) {
  const p = path.resolve(root, '.' + decodeURIComponent(url.split('?')[0]));
  if (p !== root && !p.startsWith(root + path.sep)) return null;
  return p;
}
http.createServer((req, res) => {
  const p = safePath(req.url);
  if (!p) { res.writeHead(403, { 'Content-Type': 'text/plain' }); res.end('forbidden'); return; }
  if (req.method === 'POST') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      fs.writeFile(p, body, (err) => {
        res.writeHead(err ? 500 : 200, { 'Content-Type': 'text/plain' });
        res.end(err ? 'write failed' : 'ok');
      });
    });
    return;
  }
  fs.readFile(p, (err, data) => {
    if (err) { res.writeHead(404); res.end('not found'); return; }
    res.writeHead(200, { 'Content-Type': 'application/octet-stream', 'Content-Length': data.length });
    res.end(data);
  });
}).listen(port, '0.0.0.0', () => console.log('listening on ' + port));
