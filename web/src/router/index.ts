import { createRouter, createWebHashHistory } from 'vue-router'

const routes = [
  { path: '/', redirect: '/overview' },
  { path: '/overview', name: 'overview', component: () => import('@/pages/Overview.vue'), meta: { title: '运维总览' } },
  { path: '/sites', name: 'sites', component: () => import('@/pages/SitesDecision.vue'), meta: { title: 'Site 决策中心' } },
  { path: '/sites/:id', name: 'site-detail', component: () => import('@/pages/SiteDetail.vue'), meta: { title: 'Site 详情' } },
  { path: '/iis', name: 'iis', component: () => import('@/pages/IisAnalysis.vue'), meta: { title: 'IIS / API 分析' } },
  { path: '/traffic', name: 'traffic', component: () => import('@/pages/TrafficAnalysis.vue'), meta: { title: '访问与工具行为' } },
  { path: '/server-health', name: 'server-health', component: () => import('@/pages/ServerHealth.vue'), meta: { title: '服务器性能与错误' } },
  { path: '/capacity', name: 'capacity', component: () => import('@/pages/Capacity.vue'), meta: { title: '容量驾驶舱' } },
  { path: '/process-activity', name: 'process-activity', component: () => import('@/pages/ProcessActivity.vue'), meta: { title: '进程活动' } },
  { path: '/load-tests', name: 'load-tests', component: () => import('@/pages/LoadTests.vue'), meta: { title: '压测中心' } },
  { path: '/availability', name: 'availability', component: () => import('@/pages/Availability.vue'), meta: { title: '可用性探针' } },
  { path: '/sql', name: 'sql', component: () => import('@/pages/SqlPressure.vue'), meta: { title: 'SQL 压力分析' } },
  { path: '/reports', name: 'reports', component: () => import('@/pages/Reports.vue'), meta: { title: '报表中心' } },
  { path: '/alerts', name: 'alerts', component: () => import('@/pages/Alerts.vue'), meta: { title: '预警中心' } },
  { path: '/rules', name: 'rules', component: () => import('@/pages/Rules.vue'), meta: { title: '规则配置' } },
  { path: '/notification', name: 'notification', component: () => import('@/pages/Notification.vue'), meta: { title: '通知设置' } },
  { path: '/agents', name: 'agents', component: () => import('@/pages/Agents.vue'), meta: { title: 'Agent 管理' } },
  { path: '/archive', name: 'archive', component: () => import('@/pages/Archive.vue'), meta: { title: '归档与还原' } },
  { path: '/preview/:archiveId', name: 'preview', component: () => import('@/pages/Preview.vue'), meta: { title: '归档文件预览' } },
  { path: '/user-audit', name: 'user-audit', component: () => import('@/pages/UserAudit.vue'), meta: { title: '用户操作审计' } },
  { path: '/restore', name: 'restore', component: () => import('@/pages/RestorePortal.vue'), meta: { title: '归档文件还原' } }
]

const router = createRouter({
  history: createWebHashHistory(),
  routes
})

router.afterEach(to => {
  if (to.meta?.title) document.title = `${to.meta.title} · SharePoint 监测`
})

export default router
