import axios from 'axios'
import { ElMessage } from 'element-plus'
import { useUserStore } from '@/store/user'

// 内网部署时直接相对路径；开发期通过 Vite proxy 转发到中心 API
const client = axios.create({
  baseURL: '/',
  timeout: 30000,
  // Repeated keys (serverIds=69&serverIds=14) bind to ASP.NET Core long[].
  paramsSerializer: { indexes: null }
})

client.interceptors.request.use(config => {
  // 注入操作者与角色头，对应设计文档 15.1 的简化身份传递
  const user = useUserStore()
  config.headers = config.headers ?? {}
  config.headers['X-User'] = user.actor
  config.headers['X-Role'] = user.role
  return config
})

let lastErrorToastAt = 0

client.interceptors.response.use(
  resp => resp,
  err => {
    // Switching servers or leaving a page intentionally cancels obsolete reads.
    if (axios.isCancel(err)) return Promise.reject(err)
    const message = err.response?.data?.message || err.message || '请求失败'
    console.warn('[api]', err.config?.url, message)
    // 读取类请求失败统一弹错；写操作由页面自行提示，避免重复。1 秒内去重防止刷屏。
    const method = (err.config?.method || 'get').toLowerCase()
    // 404 交给页面处理（例：站点已被移除时 Site 详情页显示"站点不存在"空态），
    // 不弹全局错误toast——避免"点开一个已删除站点的书签"变成一串报错。
    const status = err.response?.status
    const silent = (err.config as any)?.silentError === true || status === 404
    if (method === 'get' && !silent && Date.now() - lastErrorToastAt > 1000) {
      lastErrorToastAt = Date.now()
      ElMessage.error(`数据加载失败：${message}`)
    }
    return Promise.reject(err)
  }
)

export default client
