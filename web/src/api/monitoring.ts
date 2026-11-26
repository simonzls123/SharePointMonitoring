import client from './client'

// —— 看板 ——
export const fetchOverview = () => client.get('/api/dashboard/overview').then(r => r.data)
export const fetchSites = (params: any) => client.get('/api/dashboard/sites', { params }).then(r => r.data)
export const fetchSiteDecision = (id: number | string) => client.get(`/api/sites/${id}/decision`).then(r => r.data)

// —— 预警 ——
export const fetchAlerts = (params: any) => client.get('/api/alerts', { params }).then(r => r.data)
export const ackAlert = (id: number | string, comment: string) => client.post(`/api/alerts/${id}/ack`, { comment }).then(r => r.data)
export const closeAlert = (id: number | string, reason: string) => client.post(`/api/alerts/${id}/close`, { reason }).then(r => r.data)

// —— 规则 ——
export const fetchRules = () => client.get('/api/rules').then(r => r.data)
export const updateRule = (id: number, body: any) => client.put(`/api/rules/${id}`, body).then(r => r.data)

// —— 指标 ——
export const fetchTopUrls = (params?: any) => client.get('/api/iis/top-urls', { params }).then(r => r.data)
export const fetchSlowRequests = (params?: any) => client.get('/api/iis/slow-requests', { params }).then(r => r.data)
export const fetchIisTrafficTrend = (params?: any) => client.get('/api/iis/traffic-trend', { params }).then(r => r.data)
export const fetchUserActivity = (params?: any) => client.get('/api/iis/user-activity', { params }).then(r => r.data)
export const fetchTrafficOverview = (params?: any) => client.get('/api/traffic/overview', { params }).then(r => r.data)
export const fetchTopUsers = (params?: any) => client.get('/api/traffic/top-users', { params }).then(r => r.data)
export const fetchToolActivity = (params?: any) => client.get('/api/traffic/tool-activity', { params }).then(r => r.data)
export const fetchServerPerformance = (params?: any) => client.get('/api/server-health/performance', { params }).then(r => r.data)
export const fetchHealthErrors = (params?: any) => client.get('/api/server-health/errors', { params }).then(r => r.data)
export const fetchCapacityHourly = (params?: any) => client.get('/api/capacity/hourly', { params }).then(r => r.data)
export const fetchCapacityLatest = (params?: any) => client.get('/api/capacity/latest', { params }).then(r => r.data)
export const fetchServerPerfHourly = (params?: any) => client.get('/api/capacity/server-perf-hourly', { params }).then(r => r.data)
export const fetchSqlPerfHourly = (params?: any) => client.get('/api/capacity/sql-perf-hourly', { params }).then(r => r.data)
export const fetchSharePointHealthHourly = (params?: any) => client.get('/api/capacity/sharepoint-health-hourly', { params }).then(r => r.data)
export const fetchCapacityEstimate = (params: any) => client.get('/api/capacity/estimate', { params }).then(r => r.data)
export const fetchCapacityDataHealth = (params?: any) => client.get('/api/capacity/data-health', { params }).then(r => r.data)
export const fetchLoadTests = (take = 20) => client.get('/api/load-tests', { params: { take } }).then(r => r.data)
export const fetchLoadTest = (id: number) => client.get(`/api/load-tests/${id}`).then(r => r.data)
export const createLoadTest = (payload: any) => client.post('/api/load-tests', payload).then(r => r.data)
export const updateLoadTest = (id: number, payload: any) => client.put(`/api/load-tests/${id}`, payload).then(r => r.data)
export const copyLoadTest = (id: number) => client.post(`/api/load-tests/${id}/copy`).then(r => r.data)
export const deleteLoadTest = (id: number) => client.delete(`/api/load-tests/${id}`).then(r => r.data)
export const startLoadTest = (id: number) => client.post(`/api/load-tests/${id}/start`).then(r => r.data)
export const finishLoadTest = (id: number, payload: any = {}) => client.post(`/api/load-tests/${id}/finish`, payload).then(r => r.data)
export const compareLoadTests = (ids: number[]) => client.get('/api/load-tests/compare', { params: { ids } }).then(r => r.data)
export const exportLoadTest = (id: number, format: 'md' | 'pdf' | 'xlsx') =>
  client.get(`/api/load-tests/${id}/export`, { params: { format }, responseType: 'blob' }).then(r => r)

// —— 容量变更 / 下钻 / 报告 ——
export const fetchCapacityChanges = (params?: any) => client.get('/api/capacity/changes', { params }).then(r => r.data)
export const createCapacityChange = (payload: any) => client.post('/api/capacity/changes', payload).then(r => r.data)
export const deleteCapacityChange = (id: number) => client.delete(`/api/capacity/changes/${id}`).then(r => r.data)
export const importCapacityChanges = (csv: string) => client.post('/api/capacity/changes/import', { csv }).then(r => r.data)
export const fetchChangeImpact = (params?: any) => client.get('/api/capacity/change-impact', { params }).then(r => r.data)
export const fetchCapacityDrilldown = (params: any) => client.get('/api/capacity/drilldown', { params }).then(r => r.data)
export const fetchVolumeDetails = (params?: any) => client.get('/api/capacity/volume-details', { params }).then(r => r.data)
export const fetchSharePointHealthDetails = (params: any) => client.get('/api/capacity/sharepoint-health-details', { params }).then(r => r.data)
export const fetchProcessForensics = (params?: any) => client.get('/api/process-forensics', { params }).then(r => r.data)
export const fetchProcessForensicsDetail = (id: number) => client.get(`/api/process-forensics/${id}`).then(r => r.data)
export const fetchCapacityReport = (params: any) => client.get('/api/reports/capacity', { params }).then(r => r.data)
export const exportCapacityReport = (params: any, format: 'md' | 'pdf' | 'xlsx') =>
  client.get('/api/reports/capacity', { params: { ...params, format }, responseType: 'blob' }).then(r => r)

// —— 合成探针 / 浏览器延迟 ——
export const fetchProbeTargets = () => client.get('/api/availability/targets').then(r => r.data)
export const createProbeTarget = (payload: any) => client.post('/api/availability/targets', payload).then(r => r.data)
export const updateProbeTarget = (id: number, payload: any) => client.put(`/api/availability/targets/${id}`, payload).then(r => r.data)
export const deleteProbeTarget = (id: number) => client.delete(`/api/availability/targets/${id}`).then(r => r.data)
export const runProbeTarget = (id: number) => client.post(`/api/availability/targets/${id}/run`).then(r => r.data)
export const fetchProbeResults = (params?: any) => client.get('/api/availability/results', { params }).then(r => r.data)
export const recordClientTiming = (payload: any) => client.post('/api/availability/client-timings', payload).then(r => r.data)
export const fetchClientTimings = (params?: any) => client.get('/api/availability/client-timings', { params }).then(r => r.data)

// —— SharePoint 用户操作审计 ——
export const fetchSpAuditOverview = (withinMinutes = 1440) => client.get('/api/sp-audit/overview', { params: { withinMinutes } }).then(r => r.data)
export const fetchSpAudit = (params?: any) => client.get('/api/sp-audit', { params }).then(r => r.data)
export const fetchViewHeat = (withinMinutes = 1440) => client.get('/api/sp-audit/view-heat', { params: { withinMinutes } }).then(r => r.data)
export const fetchViewDetail = (params?: any) => client.get('/api/sp-audit/view-detail', { params }).then(r => r.data)
export const fetchSqlOverview = () => client.get('/api/sql/overview').then(r => r.data)
export const fetchSqlTopQueries = (top = 20) => client.get('/api/sql/top-queries', { params: { top } }).then(r => r.data)
export const fetchSqlIndexHealth = (kind?: string) => client.get('/api/sql/index-health', { params: { kind } }).then(r => r.data)
export const fetchSqlAg = () => client.get('/api/sql/ag').then(r => r.data)

// —— 预警 SLA / 维护窗口 ——
export const fetchAlertSla = (days = 30) => client.get('/api/alerts/stats/sla', { params: { days } }).then(r => r.data)
export const fetchMaintenance = (activeOnly = false) => client.get('/api/maintenance', { params: { activeOnly } }).then(r => r.data)
export const silenceObject = (objectType: string, objectId: number | null, hours: number, reason?: string) =>
  client.post('/api/maintenance/silence', { objectType, objectId, hours, reason }).then(r => r.data)

// —— Agent ——
export const fetchAgents = () => client.get('/api/agents').then(r => r.data)
// —— Agent 模块三态控制（总 PRD v2 第 9 章）——
export const fetchAgentModules = (serverNodeId: number | string) =>
  client.get(`/api/server-nodes/${serverNodeId}/agent-modules`).then(r => r.data)
export const setAgentModule = (serverNodeId: number | string, moduleKey: string, body: any) =>
  client.put(`/api/server-nodes/${serverNodeId}/agent-modules/${moduleKey}`, body).then(r => r.data)

// —— 归档 ——
export const fetchPolicies = () => client.get('/api/archive/policies').then(r => r.data)
export const createPolicy = (payload: any) => client.post('/api/archive/policies', payload).then(r => r.data)
export const updatePolicy = (id: number, payload: any) => client.put(`/api/archive/policies/${id}`, payload).then(r => r.data)
export const scanPolicy = (id: number) => client.post(`/api/archive/policies/${id}/scan`).then(r => r.data)
export const dryRunPolicy = (id: number) => client.get(`/api/archive/policies/${id}/dry-run`).then(r => r.data)
export const fetchPolicyFolders = (siteUrl?: string) => client.get('/api/archive/policies/folders', { params: { siteUrl } }).then(r => r.data)
// 归档目录树（网站集 → 目录，Agent 采集；不要求先扫描）
export const fetchSiteTree = (keyword?: string) =>
  client.get('/api/archive/sites/tree', { params: keyword ? { keyword } : {} }).then(r => r.data)
// 扫描历史（最近 N 轮 FastScan run）
export const fetchScanRuns = (take = 20) => client.get('/api/archive/scan-runs', { params: { take } }).then(r => r.data)
// 归档文件"自己的预览"：拿预览方式 + 带票据的流式 URL（只读、支持 Range）
export const fetchPreviewInfo = (archiveId: string) =>
  client.get(`/api/archive/preview/info/${encodeURIComponent(archiveId)}`).then(r => r.data)
// 交给独立 DocPreview 服务打开（PRD v3.1）：本中心提供带票据的读流/写回 URL，返回 viewerUrl/editorUrl
export const createDocPreviewSession = (archiveId: string, mode: 'view' | 'edit' = 'view') =>
  client.post(`/api/archive/${encodeURIComponent(archiveId)}/docpreview`, null, { params: { mode } }).then(r => r.data)
export const fetchAccessCollectorHealth = () => client.get('/api/archive/access/collector-health').then(r => r.data)
export const fetchOpenAudits = (archiveId?: string) => client.get('/api/archive/open-audit', { params: { archiveId } }).then(r => r.data)
export const fetchOpenAuditStats = (windowHours = 24, top = 10) =>
  client.get('/api/archive/open-audit/stats', { params: { windowHours, top } }).then(r => r.data)
// 邮件通知设置
export const fetchNotificationSettings = () => client.get('/api/notification/settings').then(r => r.data)
export const saveNotificationSettings = (payload: any) => client.put('/api/notification/settings', payload).then(r => r.data)
export const sendTestNotification = (to?: string) => client.post('/api/notification/test', { to }).then(r => r.data)
export const fetchNotificationLog = (take = 100) => client.get('/api/notification/log', { params: { take } }).then(r => r.data)

export const fetchArchiveStorageInfo = () => client.get('/api/archive/storage-info').then(r => r.data)
export const fetchArchiveStorageSettings = () => client.get('/api/archive/storage-settings').then(r => r.data)
export const updateArchiveStorageSettings = (payload: any) => client.put('/api/archive/storage-settings', payload).then(r => r.data)
export const autoRunArchive = () => client.post('/api/archive/auto-run').then(r => r.data)
// 归档项列表：status 按状态过滤；keyword 走服务端过滤（文件名/原始路径/归档 ID），
// 现场库超过 500 条时接口只返回最近 500 条，因此关键字必须在服务端过滤才不会漏。
export const fetchArchiveItems = (status?: string, keyword?: string) =>
  client.get('/api/archive/items', { params: { status, keyword } }).then(r => r.data)
export const fetchArchiveCandidates = () => client.get('/api/archive/candidates').then(r => r.data)
export const fetchArchiveItem = (archiveId: string) => client.get(`/api/archive/items/${archiveId}`).then(r => r.data)
export const approveArchive = (archiveId: string) => client.post(`/api/archive/items/${archiveId}/approve`).then(r => r.data)
export const createArchiveJob = (archiveId: string) => client.post('/api/archive/jobs', { archiveId }).then(r => r.data)
export const executeArchiveJob = (jobId: number) => client.post(`/api/archive/jobs/${jobId}/execute`).then(r => r.data)
export const requestRestore = (archiveId: string, conflictMode = 'Rename') => client.post(`/api/archive/items/${archiveId}/restore`, { conflictMode }).then(r => r.data)
export const batchApproveArchive = (archiveIds: string[]) => client.post('/api/archive/items/batch-approve', { archiveIds }).then(r => r.data)
export const batchCreateArchiveJobs = (archiveIds: string[]) => client.post('/api/archive/jobs/batch', { archiveIds }).then(r => r.data)
export const fetchArchiveSummary = () => client.get('/api/archive/summary').then(r => r.data)
// PRD V1.1 R6：归档 Agent 任务监控聚合（5s 轮询：agent 心跳 + worker 明细 + 任务摘要 + 扫描状态）
export const fetchArchiveAgentsMonitor = (staleMinutes?: number) =>
  client.get('/api/archive/agents/monitor', { params: staleMinutes ? { staleMinutes } : {} }).then(r => r.data)
// 清理离线 Agent 登记行（仍持有 Running 租约的会被后端保留）
export const pruneArchiveAgents = (olderThanMinutes = 60) =>
  client.post('/api/archive/agents/prune', { olderThanMinutes }).then(r => r.data)
