import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'
import { fileURLToPath, URL } from 'node:url'

// 内网后台：Vite 构建为静态文件，由中心 Web 服务/IIS/Nginx 托管（设计文档 5.3）
export default defineConfig({
  plugins: [vue()],
  // @silurus/ooxml 的 Rust/WASM 解析器以真实 .wasm 资产随包发布：
  // 我们自己把 wasm 拷到 public/ooxml/ 并用 wasmUrl 显式指定（不依赖打包器的资产重写），
  // 同时把该包排除出依赖预构建，避免 dev server 改写资产引用导致加载失败。
  optimizeDeps: { exclude: ['@silurus/ooxml'] },
  resolve: {
    alias: { '@': fileURLToPath(new URL('./src', import.meta.url)) }
  },
  server: {
    port: Number(process.env.PORT) || 5173,
    proxy: {
      // 开发期跨域代理到中心 API
      '/api': {
        target: 'http://localhost:5000',
        changeOrigin: true
      }
    }
  },
  build: {
    outDir: 'dist',
    chunkSizeWarningLimit: 1500
  }
})
