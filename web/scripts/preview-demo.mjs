// 起一个"本机演示"用的静态+dev 服务：打开 http://localhost:5177/preview-demo.html 即可点选本地样本预览。
// 用途：农场不可用/未部署时，先让用户在浏览器里直观看到预览效果。
import { createServer } from 'vite'
import path from 'node:path'

const root = path.resolve(import.meta.dirname, '..')
const port = Number(process.env.PORT || 5177)
const server = await createServer({ root, server: { port, strictPort: true, host: '127.0.0.1' } })
await server.listen()
console.log(`预览演示已启动：http://localhost:${port}/preview-demo.html`)
console.log('（保持本窗口/进程运行；Ctrl+C 结束）')
