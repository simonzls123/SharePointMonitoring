<script setup lang="ts">
import { ref, reactive, computed, onMounted, onUnmounted, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { fetchPolicies, createPolicy, updatePolicy, scanPolicy, fetchArchiveItems, approveArchive, createArchiveJob, executeArchiveJob, requestRestore,
  batchApproveArchive, batchCreateArchiveJobs, fetchArchiveSummary, fetchArchiveStorageInfo,
  fetchArchiveStorageSettings, updateArchiveStorageSettings, autoRunArchive, fetchArchiveAgentsMonitor, pruneArchiveAgents,
  dryRunPolicy, fetchAccessCollectorHealth, fetchPolicyFolders, fetchSiteTree, fetchScanRuns, fetchOpenAuditStats,
  createDocPreviewSession } from '@/api/monitoring'

const policies = ref<any[]>([])
const items = ref<any[]>([])
const statusFilter = ref<string>('')
const loading = ref(false)
const selected = ref<any[]>([])
const summary = ref<any>(null)
// PRD v3 R1-2：策略统计（命中/已归档/失败/最近扫描），按 policyId 索引
const policyStats = ref<Record<number, any>>({})
const storage = ref<any>(null)
// —— PRD V1.1 R6：任务监控（agent 心跳 + worker 明细 + 扫描状态，5s 轮询）——
const monitor = ref<any>(null)
const dryRunVisible = ref(false)
const dryRunLoading = ref(false)
const dryRunResult = ref<any>(null)
const accessHealth = ref<any>(null)
// —— PRD v3 R10-4/A19/A20：打开观测（只读打开成功/拒绝/写尝试 + Top 文档，5s 轮询）——
const openStats = ref<any>(null)
const folderPickerVisible = ref(false)
const folderPickerLoading = ref(false)
const folderOptions = ref<any[]>([])
const folderTree = ref<any[]>([])
const siteTree = ref<any[]>([])
const siteTreeUpdatedAt = ref<string>('')
const folderFilter = ref('')
const folderTreeRef = ref<any>(null)
const monitorTimer = ref<number | null>(null)
const historyTimer = ref<number | null>(null)

// —— 页签与列表 UI 状态（2026-09-21：整页改页签 + 该有搜索的加搜索、该分页的分页）——
// 说明：原页面把统计/监控/策略/归档项/打开观测全部竖着堆在一页，长到必须一直滚动；
// 这里按"看什么"拆成页签，每个页签内部再各自提供筛选与分页。
const tab = ref<string>('overview')
const refreshing = ref(false)

// 归档项：关键字（服务端 keyword + 本地即时过滤）、分页
const itemKeyword = ref('')
const itemPage = ref(1)
const itemPageSize = ref(20)
const itemTableRef = ref<any>(null)
let itemSearchTimer: number | null = null

// 归档策略：关键字、分页
const policyKeyword = ref('')
const policyPage = ref(1)
const policyPageSize = ref(10)
// —— Agent 监控过滤（在线/全部/离线 + 离线阈值 + 清理登记）——
const agentFilter = ref<'alive' | 'all' | 'offline'>('alive')
const agentStaleMinutes = ref<number>(5)
const pruningAgents = ref(false)
const aliveAgentCount = computed(() => (monitor.value?.agents || []).filter((a: any) => a.alive).length)
// —— 扫描历史（最近 N 轮 FastScan run）——
const scanRuns = ref<any[]>([])
async function loadScanRuns() {
  try { scanRuns.value = (await fetchScanRuns(15))?.runs || [] } catch { scanRuns.value = [] }
}
/** 扫描进度按站点聚合（同一站点多策略只留一行，避免原来"策略×站点"长表的重复噪声） */
const scanProgressRows = computed(() => {
  const map = new Map<string, any>()
  for (const s of (monitor.value?.scans || [])) {
    // 过滤演示/历史种子数据（sp.contoso.local 是种子站点，不是本农场真实站点）
    if (!s?.siteUrl || /sp\.contoso\.local|prattweb/i.test(s.siteUrl)) continue
    const cur = map.get(s.siteUrl)
    if (!cur) {
      map.set(s.siteUrl, { site: s.siteUrl, status: s.scanStatus, queued: s.itemsQueuedTotal || 0, lastScan: s.lastScanCompletedUtc, error: s.lastError })
      continue
    }
    cur.queued += s.itemsQueuedTotal || 0
    if (!cur.lastScan || (s.lastScanCompletedUtc && s.lastScanCompletedUtc > cur.lastScan)) cur.lastScan = s.lastScanCompletedUtc
    if (s.scanStatus === 'Failed') cur.status = 'Failed'
    else if (s.scanStatus === 'Running' && cur.status !== 'Failed') cur.status = 'Running'
    if (!cur.error && s.lastError) cur.error = s.lastError
  }
  return Array.from(map.values())
})
const visibleAgents = computed(() => {
  const all = monitor.value?.agents || []
  if (agentFilter.value === 'all') return all
  return all.filter((a: any) => (agentFilter.value === 'alive' ? !!a.alive : !a.alive))
})

// —— 归档项：本地即时过滤 + 分页（服务端 /api/archive/items 最多返回 500 条，分页在前端做）——
const filteredItems = computed(() => {
  const k = itemKeyword.value.trim().toLowerCase()
  if (!k) return items.value
  return items.value.filter((r: any) => [r.archiveId, r.fileName, r.originalUrl, r.siteUrl, r.sha256]
    .some((v: any) => String(v ?? '').toLowerCase().includes(k)))
})
const itemsTotal = computed(() => filteredItems.value.length)
const pagedItems = computed(() => {
  const start = (itemPage.value - 1) * itemPageSize.value
  return filteredItems.value.slice(start, start + itemPageSize.value)
})

// —— 归档策略：关键字过滤 + 分页（策略表通常不短，现场有十几条以上）——
const filteredPolicies = computed(() => {
  const k = policyKeyword.value.trim().toLowerCase()
  if (!k) return policies.value
  return policies.value.filter((r: any) => [r.name, r.scopeSiteUrl, r.folderPath, r.scopeListUrl, r.mode]
    .some((v: any) => String(v ?? '').toLowerCase().includes(k)))
})
const pagedPolicies = computed(() => {
  const start = (policyPage.value - 1) * policyPageSize.value
  return filteredPolicies.value.slice(start, start + policyPageSize.value)
})

// 概览用：状态计数 / 离线 Agent 数
function statusCount(status: string) {
  const rows = summary.value?.statusCounts || []
  return rows.find((s: any) => s.status === status)?.count ?? 0
}
const offlineAgentCount = computed(() => (monitor.value?.agents || []).length - aliveAgentCount.value)

// —— 新建/编辑归档策略 ——
const dialogVisible = ref(false)
const editingId = ref<number | null>(null)
const form = reactive<any>({
  name: '', scopeSiteUrl: '', folderPath: '', scopeListUrl: '',
  lastModifiedDays: 180, createdDays: null as number | null, minFileSizeMb: 10, maxFileSizeMb: null as number | null,
  lastAccessDays: null as number | null, accessWindowDays: 365, maxAccessCountInWindow: null as number | null,
  neverAccessedOnly: false,
  includeExtensions: '', excludePaths: '', requireApproval: true, retentionDays: 2555, dispositionAction: 'None', autoArchive: false,
  scheduleWindow: '', placeholderMode: 'ReadOnlyProxy', onlineOpenEnabled: true, enabled: true
})
function openCreate() {
  editingId.value = null
  Object.assign(form, {
    name: '', scopeSiteUrl: '', folderPath: '', scopeListUrl: '',
    lastModifiedDays: 180, createdDays: null, minFileSizeMb: 10, maxFileSizeMb: null,
    lastAccessDays: null, accessWindowDays: 365, maxAccessCountInWindow: null, neverAccessedOnly: false,
    includeExtensions: '', excludePaths: '', requireApproval: true, retentionDays: 2555, dispositionAction: 'None', autoArchive: false,
    scheduleWindow: '', placeholderMode: 'ReadOnlyProxy', onlineOpenEnabled: true, enabled: true
  })
  dialogVisible.value = true
}
function openEdit(row: any) {
  editingId.value = row.id
  Object.assign(form, {
    name: row.name, scopeSiteUrl: row.scopeSiteUrl, folderPath: row.folderPath, scopeListUrl: row.scopeListUrl,
    lastModifiedDays: row.lastModifiedDays, createdDays: row.createdDays, minFileSizeMb: row.minFileSizeMb, maxFileSizeMb: row.maxFileSizeMb,
    lastAccessDays: row.lastAccessDays, accessWindowDays: row.accessWindowDays ?? 365,
    maxAccessCountInWindow: row.maxAccessCountInWindow, neverAccessedOnly: !!row.neverAccessedOnly,
    includeExtensions: row.includeExtensions, excludePaths: row.excludePaths,
    requireApproval: row.requireApproval, retentionDays: row.retentionDays, dispositionAction: row.dispositionAction || 'None',
    autoArchive: !!row.autoArchive, scheduleWindow: row.scheduleWindow || '',
    placeholderMode: row.placeholderMode || 'ReadOnlyProxy', onlineOpenEnabled: row.onlineOpenEnabled !== false,
    enabled: row.enabled !== false
  })
  dialogVisible.value = true
}

/// PRD v3 A22：策略启停（统一转换/回滚演练的第一步——停用后 Agent 不再收到该策略、扫描与自动归档均跳过）
function policyPayload(row: any) {
  return {
    name: row.name, scopeSiteUrl: row.scopeSiteUrl, folderPath: row.folderPath, scopeListUrl: row.scopeListUrl,
    lastModifiedDays: row.lastModifiedDays, createdDays: row.createdDays,
    minFileSizeMb: row.minFileSizeMb, maxFileSizeMb: row.maxFileSizeMb,
    lastAccessDays: row.lastAccessDays, accessWindowDays: row.accessWindowDays,
    maxAccessCountInWindow: row.maxAccessCountInWindow, neverAccessedOnly: !!row.neverAccessedOnly,
    includeExtensions: row.includeExtensions, excludePaths: row.excludePaths,
    requireApproval: row.requireApproval, retentionDays: row.retentionDays,
    dispositionAction: row.dispositionAction || 'None', autoArchive: !!row.autoArchive,
    scheduleWindow: row.scheduleWindow, placeholderMode: row.placeholderMode,
    onlineOpenEnabled: row.onlineOpenEnabled !== false, enabled: row.enabled
  }
}
async function togglePolicyEnabled(row: any) {
  const next = !row.enabled
  try {
    await updatePolicy(row.id, { ...policyPayload(row), enabled: next })
    row.enabled = next
    ElMessage.success(next ? '策略已启用' : '策略已停用（Agent 不再收到、扫描与自动归档跳过）')
  } catch (e: any) {
    ElMessage.error('切换失败：' + (e?.message || e))
  }
}
// 自动归档隐含免审批：打开自动归档时强制关闭“归档前需审批”
function onAutoArchiveChange(v: boolean) { if (v) form.requireApproval = false }
async function submitPolicy() {
  if (!form.name) { ElMessage.warning('请填写策略名称'); return }
  try {
    if (editingId.value) { await updatePolicy(editingId.value, { ...form }); ElMessage.success('策略已更新') }
    else { await createPolicy({ ...form }); ElMessage.success('策略已创建') }
    dialogVisible.value = false
    loadPolicies()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '保存策略失败') }
}

// 策略归档模式标签
function policyMode(row: any) {
  if (row.autoArchive) return { text: '自动归档', type: 'danger' }
  if (!row.requireApproval) return { text: '免审批', type: 'warning' }
  return { text: '人工审批', type: 'info' }
}
// 立即执行一轮自动归档
async function doAutoRun() {
  try { await ElMessageBox.confirm('立即对“自动归档”策略的已审批项执行一轮归档（将按 SHA256 校验后删源）。继续？', '执行自动归档', { type: 'warning' }) }
  catch { return }
  try {
    const r = await autoRunArchive()
    if (r.policies === 0) ElMessage.info('没有启用“自动归档”的策略')
    else ElMessage.success(`自动归档完成：选中 ${r.picked}，归档 ${r.archived}，失败 ${r.failed}`)
    loadItems(); loadSummary()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '自动归档执行失败') }
}

async function loadPolicies() {
  try {
    const r = await fetchPolicies()
    policies.value = r.items
    // PRD v3 R1-2：策略列表展示命中数/已归档数/失败数/最近扫描
    policyStats.value = {}
    for (const s of (r.stats || [])) policyStats.value[s.policyId] = s
  }
  catch { /* 错误提示由 api/client 统一弹出 */ }
}
async function loadStorage() {
  try { storage.value = await fetchArchiveStorageInfo() }
  catch { /* 忽略 */ }
}

// —— 存储设置（可编辑安全子集：后端/根目录/容器/还原入口/只读打开入口；加密密钥只读）——
const settingsDialog = ref(false)
const settingsInfo = ref<any>(null)
const settingsForm = reactive<any>({ backend: 'Local', storageRoot: '', azureContainer: '', restoreUrlBase: '', openUrlBase: '' })
async function openSettings() {
  try {
    const s = await fetchArchiveStorageSettings()
    settingsInfo.value = s
    Object.assign(settingsForm, {
      backend: s.backend || 'Local', storageRoot: s.storageRoot || '', azureContainer: s.azureContainer || '',
      restoreUrlBase: s.restoreUrlBase || '', openUrlBase: s.openUrlBase || ''
    })
    settingsDialog.value = true
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '加载存储设置失败（需 SystemAdmin）') }
}
async function submitSettings() {
  try {
    const r = await updateArchiveStorageSettings({ ...settingsForm })
    settingsDialog.value = false
    loadStorage()
    if (r?.restartRequired) ElMessageBox.alert('已保存。存储后端 / 根目录的改动需重启 API 后才生效；还原入口与只读打开入口 URL 已即时生效。', '需重启生效', { type: 'warning' })
    else ElMessage.success('存储设置已保存（即时生效）')
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '保存失败') }
}
async function loadItems() {
  loading.value = true
  try {
    // 服务端按关键字过滤（库超 500 条时只取最近 500 条，必须在服务端搜才不会漏）
    items.value = (await fetchArchiveItems(statusFilter.value || undefined, itemKeyword.value.trim() || undefined)).items
    const maxPage = Math.max(1, Math.ceil(filteredItems.value.length / itemPageSize.value))
    if (itemPage.value > maxPage) itemPage.value = maxPage
  }
  catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
async function loadSummary() {
  try { summary.value = await fetchArchiveSummary() }
  catch { /* 错误提示由 api/client 统一弹出 */ }
}

function onSelectionChange(rows: any[]) { selected.value = rows }
/** 清空表格勾选（批量操作后调用，避免选中项残留到下一轮数据） */
function clearSelection() { itemTableRef.value?.clearSelection?.(); selected.value = [] }
/** 关键字输入：本地即时过滤 + 350ms 防抖后回服务端精确搜索 */
function onItemSearchInput() {
  if (itemSearchTimer != null) window.clearTimeout(itemSearchTimer)
  itemSearchTimer = window.setTimeout(() => { itemPage.value = 1; loadItems() }, 350)
}
function onItemFilterChange() { itemPage.value = 1; loadItems() }
function clearItemFilters() { itemKeyword.value = ''; statusFilter.value = ''; itemPage.value = 1; loadItems() }
/** 概览页的状态卡片/快捷入口 → 跳到"归档项"页签并按状态过滤 */
function jumpToItems(status = '') { statusFilter.value = status; itemPage.value = 1; tab.value = 'items'; loadItems() }
/** 页头"刷新数据"：一次拉齐当前页面用到的所有数据源 */
async function refreshAll() {
  refreshing.value = true
  try { await Promise.all([loadPolicies(), loadItems(), loadSummary(), loadStorage(), loadMonitor(), loadAccessHealth(), loadOpenStats(), loadScanRuns()]) }
  finally { refreshing.value = false }
}

async function batchApprove() {
  const ids = selected.value.filter(r => r.status === 'Candidate').map(r => r.archiveId)
  if (!ids.length) { ElMessage.warning('请勾选候选项'); return }
  try { await ElMessageBox.confirm(`确认批量审批 ${ids.length} 项？`, '批量审批', { type: 'warning' }) }
  catch { return }
  try {
    const r = await batchApproveArchive(ids)
    ElMessage.success(`审批成功 ${r.approved.length} 项，失败 ${r.failed.length} 项`)
    clearSelection()
    await loadItems()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '批量审批失败') }
}

async function batchArchive() {
  const ids = selected.value.filter(r => r.status === 'Approved' || r.status === 'ArchivePending').map(r => r.archiveId)
  if (!ids.length) { ElMessage.warning('请勾选已审批/待归档项'); return }
  try { await ElMessageBox.confirm(`确认批量下发归档 ${ids.length} 项？将校验 SHA256、创建占位后删源。`, '批量归档', { type: 'warning' }) }
  catch { return }
  // 演示单进程：逐项创建任务并执行（生产由 Archive.Agent 领取 /api/archive/jobs/batch 创建的任务执行）
  let ok = 0, fail = 0, queued = 0
  for (const id of ids) {
    try {
      const job = await createArchiveJob(id)
      const res = await executeArchiveJob(job.jobId)
      if (res.success) ok++
      else if (res.code === 'CenterGatewayUnavailable') queued++   // 中心没通道 → 交给 Agent，不算失败
      else fail++
    }
    catch { fail++ }
  }
  if (queued > 0) ElMessage.info(`${queued} 项已交给服务器上的归档 Agent 执行（通常 5-15 秒完成，列表会自动刷新）`)
  ElMessage.success(`批量归档：本机执行成功 ${ok}，交由 Agent ${queued}，失败 ${fail}`)
  clearSelection()
  await loadItems(); loadSummary()
}

async function doScan(p: any) {
  try { const r = await scanPolicy(p.id); ElMessage.success(`扫描完成：候选 ${r.scanned}，新建 ${r.created}`); loadItems() }
  catch (e: any) { ElMessage.error(e?.response?.data?.message || '扫描失败') }
}

async function approve(row: any) {
  try { await ElMessageBox.confirm(`确认审批「${row.fileName}」进入归档流程？`, '审批确认', { type: 'warning' }) }
  catch { return } // 用户取消
  try {
    await approveArchive(row.archiveId)
    ElMessage.success('已审批')
    loadItems()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '审批失败') }
}

async function archive(row: any) {
  try { await ElMessageBox.confirm(`确认归档「${row.fileName}」？将先校验 SHA256、创建占位快捷方式后删源。`, '归档确认', { type: 'warning' }) }
  catch { return } // 用户取消
  try {
    const job = await createArchiveJob(row.archiveId)
    const result = await executeArchiveJob(job.jobId)
    if (result.success) ElMessage.success(`归档成功 ${result.sha256?.substring(0,12)}...`)
    else if (result.code === 'CenterGatewayUnavailable') ElMessage.info(result.message || '任务已提交，等待服务器上的归档 Agent 执行（通常 5-15 秒）')
    else ElMessage.error(`归档失败 [${result.code}] ${result.message}`)
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '归档请求失败') }
  loadItems()
}

async function restore(row: any) {
  try { await ElMessageBox.confirm(`确认还原「${row.fileName}」到原路径？`, '还原确认', { type: 'warning' }) }
  catch { return } // 用户取消
  try {
    const job = await requestRestore(row.archiveId, 'Rename')
    const result = await executeArchiveJob(job.jobId)
    if (result.success) ElMessage.success(`还原成功 → ${result.restoredServerRelativeUrl}`)
    else if (result.code === 'CenterGatewayUnavailable') ElMessage.info(result.message || '任务已提交，等待服务器上的归档 Agent 执行（通常 5-15 秒）')
    else ElMessage.error(`还原失败 [${result.code}] ${result.message}`)
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '还原请求失败') }
  loadItems()
}

function statusTag(s?: string) {
  if (s === 'Archived') return 'success'
  if (s === 'Restored') return 'success'
  if (s?.endsWith('Failed')) return 'danger'
  if (s === 'Candidate' || s === 'Approved') return 'info'
  return 'warning'
}

/** 归档项状态的中文名（表格里直接看英文枚举不好读） */
function statusText(s?: string) {
  if (s === 'Candidate') return '候选'
  if (s === 'Approved') return '已审批'
  if (s === 'ArchivePending') return '待归档'
  if (s === 'Archived') return '已归档'
  if (s === 'Restored') return '已还原'
  if (s === 'ArchiveFailed') return '归档失败'
  if (s === 'RestoreFailed') return '还原失败'
  return s || '-'
}

// —— PRD V1.1 R6：任务监控轮询（5s；页面卸载即停）——
async function loadMonitor() {
  try { monitor.value = await fetchArchiveAgentsMonitor(agentStaleMinutes.value) }
  catch { /* 轮询失败静默，下一轮重试 */ }
}
async function reloadMonitor() { await loadMonitor() }
/** 清理离线 Agent 登记行：后端会保留"仍持有 Running 租约"的 Agent，返回逐条原因 */
async function pruneOfflineAgents() {
  pruningAgents.value = true
  try {
    const r = await pruneArchiveAgents(Math.max(agentStaleMinutes.value, 1))
    ElMessage.success(`已清理离线 Agent ${r.removedCount} 个${r.keptCount ? `；保留 ${r.keptCount} 个（心跳新鲜/仍持有任务租约）` : ''}`)
    await loadMonitor()
  } catch (e: any) {
    ElMessage.error('清理失败：' + (e?.message || e))
  } finally { pruningAgents.value = false }
}
function agentStatusTag(s?: string) {
  if (s === 'Online') return 'success'
  if (s === 'Stale') return 'danger'
  if (s === 'ConfigMismatch') return 'warning'
  return 'info'
}
function agentStatusText(s?: string) {
  if (s === 'Online') return '在线'
  if (s === 'Stale') return '心跳中断'
  if (s === 'ConfigMismatch') return '网站集绑定不一致'
  return s || '未知'
}
function workerStatusTag(s?: string) {
  if (s === 'Running' || s === 'Claiming') return 'success'
  if (s === 'Stale') return 'danger'
  return 'info'
}
function workerStatusText(s?: string) {
  if (s === 'Running') return '执行中'
  if (s === 'Claiming') return '领取中'
  if (s === 'Stale') return '心跳中断'
  return s === 'Idle' ? '空闲' : (s || '未知')
}
function fmtBytes(n?: number) {
  if (n == null || n <= 0) return '-'
  if (n >= 1024 ** 3) return (n / 1024 ** 3).toFixed(2) + ' GB'
  if (n >= 1024 ** 2) return (n / 1024 ** 2).toFixed(1) + ' MB'
  return (n / 1024).toFixed(0) + ' KB'
}
function fmtBps(n?: number) {
  if (n == null || n <= 0) return '-'
  return fmtBytes(n) + '/s'
}
function workerPercent(w: any) {
  // 进度条 = processedBytes / fileLength（fileLength 缺失时显示不确定进度）
  const total = w?.fileLength
  if (!total || total <= 0) return null
  const pct = Math.min(100, Math.round(((w?.processedBytes || 0) / total) * 100))
  return pct
}
function siteSummary(site: string) {
  return (monitor.value?.sites || []).find((s: any) => s.site === site)
}
// PRD v3 R6：一机一 Agent 可绑多网站集
function agentSites(ag: any): string[] {
  const s = ag?.sites
  if (Array.isArray(s) && s.length) return s
  return ag?.siteUrl ? [ag.siteUrl] : []
}
function agentSummary(ag: any) {
  const sites = agentSites(ag)
  const rows = (monitor.value?.sites || []).filter((s: any) => sites.includes(s.site))
  if (!rows.length) return null
  return rows.reduce((acc: any, r: any) => ({
    pending: acc.pending + (r.pending || 0),
    running: acc.running + (r.running || 0),
    completed: acc.completed + (r.completed || 0),
    failed: acc.failed + (r.failed || 0)
  }), { pending: 0, running: 0, completed: 0, failed: 0 })
}
/** PRD v3 R1：保存/执行前预估命中（含访问热度条件复算与数据可信度） */
async function doDryRun(row: any) {
  dryRunLoading.value = true
  dryRunVisible.value = true
  dryRunResult.value = null
  try {
    dryRunResult.value = await dryRunPolicy(row.id)
  } catch (e: any) {
    ElMessage.error('预估失败：' + (e?.message || e))
    dryRunVisible.value = false
  } finally {
    dryRunLoading.value = false
  }
}

/** 访问采集组件健康度（水位 + 可信起点） */
async function loadAccessHealth() {
  try { accessHealth.value = await fetchAccessCollectorHealth() } catch { accessHealth.value = null }
}

/** PRD v3 R10-4/A19：打开观测统计（近 24 小时） */
async function loadOpenStats() {
  try { openStats.value = await fetchOpenAuditStats(24, 10) } catch { openStats.value = null }
}

function openResultType(result?: string) {
  if (result === 'Allowed') return 'success'
  if (result === 'DeniedWrite') return 'danger'
  if (typeof result === 'string' && result.startsWith('Denied')) return 'warning'
  return 'info'
}

/**
 * 选择归档目录：读"网站集 → 目录"树（Agent 采集，不要求先扫描）。
 * 现场口径：管理中心要能打开 SP 中**所有网站集**的树结构，选一个目录，在该目录里设条件。
 */
async function openFolderPicker() {
  folderPickerVisible.value = true
  folderFilter.value = ''
  await reloadSiteTree()
}

/** 目录树里要去掉的系统容器：Lists（系统列表容器，含 TaxonomyHiddenList 等）、FormServerTemplates（表单模板库） */
const SYSTEM_TREE_NODE = /\/(Lists|FormServerTemplates|_catalogs|_layouts|_private|siteassets\/_catalogs)(\/|$)/i

function pruneTreeNodes(nodes: any[]): any[] {
  const out: any[] = []
  for (const n of nodes || []) {
    if (SYSTEM_TREE_NODE.test(n.path || '')) continue
    out.push({ ...n, children: pruneTreeNodes(n.children || []) })
  }
  return out
}

async function reloadSiteTree() {
  folderPickerLoading.value = true
  try {
    const r = await fetchSiteTree()
    siteTreeUpdatedAt.value = r?.updatedAt || ''
    // 网站集作为根节点：name = 站点路径末段（或 URL），path = 站点 server-relative 路径
    siteTree.value = (r?.sites || []).map((s: any) => ({
      name: s.name || (s.sitePath || s.siteUrl || '').replace(/\/+$/, '').split('/').pop() || s.siteUrl,
      path: s.sitePath || s.siteUrl,
      siteUrl: s.siteUrl,
      isSite: true,
      children: pruneTreeNodes(s.folders || []).map((f: any) => ({ ...f, isSite: false }))
    }))
  } catch (e: any) {
    siteTree.value = []
    ElMessage.error('读取网站集目录树失败：' + (e?.message || e))
  } finally {
    folderPickerLoading.value = false
  }
}

/** 双击树节点：网站集节点 = 整个网站集；目录节点 = 该目录 */
function pickFolder(node: any) {
  if (node?.isSite) {
    form.scopeSiteUrl = node.siteUrl || form.scopeSiteUrl
    form.folderPath = ''
    ElMessage.info('已选择整个网站集（未设条件时 = 整站归档）')
    return
  }
  if (node?.path) {
    // 从 path 反推网站集（/sites/A/... → http://host/sites/A）
    const site = siteTree.value.find((s: any) => node.path.toLowerCase().startsWith(String(s.path).toLowerCase() + '/'))
    if (site?.siteUrl) form.scopeSiteUrl = site.siteUrl
    form.folderPath = node.path
  }
}

/** 树形选择器过滤（按路径/名称关键字） */
function filterFolderNode(value: string, data: any) {
  if (!value) return true
  const v = value.toLowerCase()
  return (data.path || '').toLowerCase().includes(v) || (data.name || '').toLowerCase().includes(v)
}
watch(folderFilter, v => folderTreeRef.value?.filter?.(v))
function onFolderNodeClick(data: any) { form.folderPath = data.path }
function clearFolderPath() { form.folderPath = '' }

/** 归档文件"自己的预览"（只读）：新开页签进入预览页，支持大文件流式/不支持格式直接下载 */
function openPreview(row: any) {
  if (!row?.archiveId) { ElMessage.warning('缺少归档 ID'); return }
  const url = `${location.origin}${location.pathname}#/preview/${encodeURIComponent(row.archiveId)}`
  window.open(url, '_blank', 'noopener')
}

/**
 * 交给**独立 DocPreview 服务**打开（PRD v3.1 对接）：
 * 本中心当业务系统，提供带票据的读流 URL（编辑场景再加写回 URL），DocPreview 返回 viewerUrl。
 * 好处：归档中心不再自己维护老格式转换/损坏修复/编辑器，统一走 DocPreview。
 */
const docPreviewLoading = ref('')

async function openInDocPreview(row: any, mode: 'view' | 'edit' = 'view') {
  if (!row?.archiveId) { ElMessage.warning('缺少归档 ID'); return }
  docPreviewLoading.value = `${row.archiveId}:${mode}`
  try {
    const data = await createDocPreviewSession(row.archiveId, mode)
    const url = mode === 'edit' ? (data.editorUrl || data.viewerUrl) : data.viewerUrl
    if (!url) { ElMessage.error('DocPreview 未返回可打开的地址'); return }
    window.open(url, '_blank', 'noopener')
    ElMessage.success(mode === 'edit' ? '已在 DocPreview 中打开编辑' : '已在 DocPreview 中打开预览')
  } catch (e: any) {
    const msg = e?.response?.data?.message || e?.message || '创建 DocPreview 会话失败'
    const detail = e?.response?.data?.detail
    ElMessage.error(detail ? `${msg}：${detail}` : msg)
  } finally {
    docPreviewLoading.value = ''
  }
}

function collectorHealthy(c: any) { return !!c?.healthy }

function lastHeartbeatText(t?: string) {
  if (!t) return '-'
  const d = new Date(t)
  return d.toLocaleString('zh-CN', { hour12: false })
}

/** 紧凑时间：列表里放 MM-DD HH:mm，完整时间看相邻列或详情 */
function fmtShortTime(t?: string) {
  if (!t) return '-'
  const d = new Date(t)
  if (Number.isNaN(d.getTime())) return '-'
  const p = (n: number) => String(n).padStart(2, '0')
  return `${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}`
}

onMounted(() => {
  loadPolicies(); loadItems(); loadSummary(); loadStorage(); loadMonitor(); loadAccessHealth(); loadOpenStats(); loadScanRuns()
  // 5s 轮询：只在相关页签可见时发请求（整页原来一直轮询，切到别的页签也白刷）
  monitorTimer.value = window.setInterval(() => {
    if (document.hidden) return
    if (tab.value === 'monitor' || tab.value === 'overview') loadMonitor()
    if (tab.value === 'open' || tab.value === 'overview') loadOpenStats()
  }, 5000)
  // 扫描历史粒度粗（一轮几分钟），30 秒刷新一次即可
  historyTimer.value = window.setInterval(() => loadScanRuns(), 30000)
})
onUnmounted(() => {
  if (monitorTimer.value != null) { window.clearInterval(monitorTimer.value); monitorTimer.value = null }
  if (historyTimer.value != null) { window.clearInterval(historyTimer.value); historyTimer.value = null }
  if (itemSearchTimer != null) { window.clearTimeout(itemSearchTimer); itemSearchTimer = null }
})

// 切页签时才拉该页签的数据，避免"打开页面就把所有表都请求一遍"
watch(tab, t => {
  if (t === 'overview') { loadSummary(); loadMonitor() }
  else if (t === 'items') loadItems()
  else if (t === 'policies') loadPolicies()
  else if (t === 'monitor') { loadMonitor(); loadAccessHealth(); loadScanRuns() }
  else if (t === 'open') loadOpenStats()
})
</script>

<template>
  <div class="archive-page">
    <!-- 页头：标题 + 全局操作（原来的页面没有页头，操作按钮散在各卡片里） -->
    <div class="page-head">
      <div class="head-main">
        <div class="head-title">
          <el-icon class="head-icon"><FolderOpened /></el-icon>
          <span>归档与还原</span>
        </div>
        <div class="head-sub">
          冷数据识别 → 审批 → 归档（SHA256 校验通过后删源、保留占位）→ 只读打开 / 还原
          <template v-if="summary"> ｜ 已归档 <b>{{ summary.archivedCount }}</b> 个 · <b>{{ summary.archivedGb }}</b> GB</template>
        </div>
      </div>
      <div class="head-actions">
        <el-button :loading="refreshing" @click="refreshAll">
          <el-icon><Refresh /></el-icon><span>刷新数据</span>
        </el-button>
        <el-button @click="openSettings">
          <el-icon><Setting /></el-icon><span>存储设置</span>
        </el-button>
        <el-button type="primary" @click="openCreate">
          <el-icon><Plus /></el-icon><span>新建归档策略</span>
        </el-button>
      </div>
    </div>

    <el-tabs v-model="tab" class="archive-tabs">
      <!-- ==================== 概览 ==================== -->
      <el-tab-pane name="overview">
        <template #label><span class="tab-label"><el-icon><Odometer /></el-icon>概览</span></template>
        <div class="pane">
          <div class="stat-grid">
            <div class="stat-card">
              <div class="stat-icon blue"><el-icon><Files /></el-icon></div>
              <div>
                <div class="stat-value">{{ summary?.archivedCount ?? '-' }}</div>
                <div class="stat-label">已归档文件数</div>
              </div>
            </div>
            <div class="stat-card">
              <div class="stat-icon indigo"><el-icon><Coin /></el-icon></div>
              <div>
                <div class="stat-value">{{ summary?.archivedGb ?? '-' }}<small> GB</small></div>
                <div class="stat-label">归档总量</div>
              </div>
            </div>
            <div class="stat-card">
              <div class="stat-icon green"><el-icon><DataLine /></el-icon></div>
              <div>
                <div class="stat-value">{{ summary?.reclaimedSourceGb ?? '-' }}<small> GB</small></div>
                <div class="stat-label">释放源库空间</div>
              </div>
            </div>
            <div class="stat-card">
              <div class="stat-icon orange"><el-icon><OfficeBuilding /></el-icon></div>
              <div>
                <div class="stat-value">{{ (summary?.bySite || []).length }}</div>
                <div class="stat-label">覆盖站点数</div>
              </div>
            </div>
          </div>

          <el-card shadow="never" class="section-card">
            <template #header>
              <div class="card-head">
                <span class="card-title">归档项状态</span>
                <span class="card-sub">点任意一项跳到「归档项」页签并按该状态过滤</span>
              </div>
            </template>
            <div class="chip-row">
              <div class="chip" @click="jumpToItems('Candidate')">候选待审批 <b>{{ statusCount('Candidate') }}</b></div>
              <div class="chip" @click="jumpToItems('Approved')">已审批 <b>{{ statusCount('Approved') }}</b></div>
              <div class="chip" @click="jumpToItems('ArchivePending')">待归档 <b>{{ statusCount('ArchivePending') }}</b></div>
              <div class="chip" @click="jumpToItems('Archived')">已归档 <b>{{ statusCount('Archived') }}</b></div>
              <div class="chip" @click="jumpToItems('ArchiveFailed')">归档失败 <b>{{ statusCount('ArchiveFailed') }}</b></div>
              <div class="chip" @click="jumpToItems('Restored')">已还原 <b>{{ statusCount('Restored') }}</b></div>
              <div class="chip" @click="jumpToItems('')">查看全部 →</div>
            </div>
            <div class="chip-row" style="margin-top:10px">
              <span class="chip static">保留期治理</span>
              <span class="chip static">30 天内到期 <b>{{ summary?.expiringSoon ?? 0 }}</b></span>
              <span class="chip static">已到期（可处置） <b>{{ summary?.expired ?? 0 }}</b></span>
              <span class="chip static">法务保全（不可处置） <b>{{ summary?.onLegalHold ?? 0 }}</b></span>
            </div>
          </el-card>

          <el-card shadow="never" class="section-card">
            <template #header>
              <div class="card-head">
                <span class="card-title">存储与还原入口</span>
                <el-button size="small" type="primary" plain @click="openSettings">编辑存储设置</el-button>
              </div>
            </template>
            <el-descriptions v-if="storage" :column="2" border size="small">
              <el-descriptions-item label="存储后端">{{ storage.backend }}</el-descriptions-item>
              <el-descriptions-item label="存储位置">{{ storage.location }}</el-descriptions-item>
              <el-descriptions-item label="静态加密">
                <el-tag :type="storage.encrypted ? 'success' : 'warning'" size="small">
                  {{ storage.encrypted ? '已启用（' + storage.encryptionAlgo + '）' : '未启用' }}
                </el-tag>
              </el-descriptions-item>
              <el-descriptions-item label="用户还原入口">{{ storage.restoreUrlBase }}</el-descriptions-item>
              <el-descriptions-item label="只读打开入口">{{ storage.openUrlBase || '（未单独配置：用服务器 appsettings 默认）' }}</el-descriptions-item>
            </el-descriptions>
            <el-empty v-else description="正在读取存储信息…" :image-size="60" />
          </el-card>
        </div>
      </el-tab-pane>

      <!-- ==================== 归档项 ==================== -->
      <el-tab-pane name="items">
        <template #label>
          <span class="tab-label">
            <el-icon><Files /></el-icon>归档项
            <el-tag v-if="itemsTotal" size="small" round class="tab-badge">{{ itemsTotal }}</el-tag>
          </span>
        </template>
        <div class="pane">
          <el-card shadow="never" class="section-card">
            <template #header>
              <div class="card-head">
                <span class="card-title">归档项</span>
                <span class="card-sub">
                  命中 {{ itemsTotal }} 条 · 每页 {{ itemPageSize }} 条
                  <template v-if="statusFilter || itemKeyword">（已按条件过滤）</template>
                </span>
              </div>
            </template>

            <div class="toolbar">
              <el-input v-model="itemKeyword" clearable class="search-input"
                placeholder="搜索文件名 / 原始路径 / 归档 ID / SHA256" @input="onItemSearchInput" @clear="onItemSearchInput">
                <template #prefix><el-icon><Search /></el-icon></template>
              </el-input>
              <el-select v-model="statusFilter" class="status-select" placeholder="全部状态" clearable @change="onItemFilterChange">
                <el-option label="候选" value="Candidate" />
                <el-option label="已审批" value="Approved" />
                <el-option label="待归档" value="ArchivePending" />
                <el-option label="已归档" value="Archived" />
                <el-option label="已还原" value="Restored" />
                <el-option label="失败" value="ArchiveFailed" />
              </el-select>
              <el-button @click="loadItems"><el-icon><Refresh /></el-icon><span>刷新</span></el-button>
              <el-button v-if="statusFilter || itemKeyword" link type="primary" @click="clearItemFilters">清除筛选</el-button>
              <div class="toolbar-right">
                <el-button type="primary" plain :disabled="!selected.length" @click="batchApprove">批量审批（{{ selected.length }}）</el-button>
                <el-button type="warning" plain :disabled="!selected.length" @click="batchArchive">批量归档（{{ selected.length }}）</el-button>
              </div>
            </div>

            <el-table ref="itemTableRef" :data="pagedItems" v-loading="loading" size="small" row-key="archiveId"
              empty-text="暂无数据" @selection-change="onSelectionChange">
              <el-table-column type="selection" width="44" :reserve-selection="true" />
              <el-table-column prop="archiveId" label="归档 ID" width="200" show-overflow-tooltip />
              <el-table-column prop="fileName" label="文件名" min-width="200" show-overflow-tooltip />
              <el-table-column prop="originalUrl" label="原始路径" min-width="240" show-overflow-tooltip />
              <el-table-column label="大小 MB" width="100" align="right">
                <template #default="{ row }">{{ (row.fileLength / 1024 / 1024).toFixed(1) }}</template>
              </el-table-column>
              <el-table-column label="状态" width="110">
                <template #default="{ row }"><el-tag :type="statusTag(row.status)" size="small">{{ statusText(row.status) }}</el-tag></template>
              </el-table-column>
              <el-table-column label="归档时间" width="160">
                <template #default="{ row }">{{ row.archivedAt ? lastHeartbeatText(row.archivedAt) : '-' }}</template>
              </el-table-column>
              <el-table-column prop="sha256" label="SHA256" width="150" show-overflow-tooltip />
              <el-table-column label="操作" width="250" fixed="right">
                <template #default="{ row }">
                  <el-button v-if="row.status==='Archived'" size="small" type="success" @click="openPreview(row)">预览</el-button>
                  <el-button v-if="row.status==='Archived'" size="small" type="primary" plain
                             :loading="docPreviewLoading===`${row.archiveId}:view`" @click="openInDocPreview(row,'view')">DocPreview</el-button>
                  <el-button v-if="row.status==='Archived'" size="small" type="warning" plain
                             :loading="docPreviewLoading===`${row.archiveId}:edit`" @click="openInDocPreview(row,'edit')">编辑</el-button>
                  <el-button v-if="row.status==='Candidate'" size="small" @click="approve(row)">审批</el-button>
                  <el-button v-if="row.status==='Approved' || row.status==='ArchivePending'" size="small" type="primary" @click="archive(row)">归档</el-button>
                  <el-button v-if="row.status==='Archived'" size="small" type="warning" @click="restore(row)">还原</el-button>
                </template>
              </el-table-column>
            </el-table>

            <div class="pager">
              <el-pagination background layout="total, sizes, prev, pager, next, jumper" :total="itemsTotal"
                v-model:current-page="itemPage" v-model:page-size="itemPageSize" :page-sizes="[10, 20, 50, 100]"
                @size-change="itemPage = 1" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <!-- ==================== 任务监控 ==================== -->
      <el-tab-pane name="monitor">
        <template #label>
          <span class="tab-label">
            <el-icon><Monitor /></el-icon>任务监控
            <el-tag v-if="offlineAgentCount > 0" size="small" round type="warning" class="tab-badge">{{ offlineAgentCount }} 离线</el-tag>
          </span>
        </template>
        <div>
  <!-- PRD V1.1 R6：任务监控（5s 自动轮询）——每网站集 Agent 一张卡片：心跳 + worker 槽位 + 任务摘要 + 扫描状态 -->
  <!-- 注意：这里不能只在"有 Agent 时"才渲染整张卡——一台 Agent 都没登记时页签会整片空白（现场看到的"点进去什么都没有"） -->
  <div v-if="monitor" style="margin-bottom:16px">
    <el-card>
      <template #header>
        <div style="display:flex;align-items:center;justify-content:space-between">
          <b>归档任务监控</b>
          <span style="color:#909399;font-size:12px">5 秒自动刷新 · 最后更新 {{ lastHeartbeatText(monitor.generatedAt) }}</span>
        </div>
        <div style="display:flex;align-items:center;gap:12px;margin-top:8px;flex-wrap:wrap">
          <!-- 历史演练/测试的 Agent 会长期留在登记表里 → 提供 在线/全部/离线 过滤 + 清理离线登记 -->
          <el-radio-group v-model="agentFilter" size="small">
            <el-radio-button label="alive">在线（{{ aliveAgentCount }}）</el-radio-button>
            <el-radio-button label="all">全部（{{ (monitor.agents || []).length }}）</el-radio-button>
            <el-radio-button label="offline">离线（{{ (monitor.agents || []).length - aliveAgentCount }}）</el-radio-button>
          </el-radio-group>
          <el-input-number v-model="agentStaleMinutes" :min="1" :max="1440" size="small" style="width:110px"
            @change="reloadMonitor" />
          <span style="color:#909399;font-size:12px">分钟无心跳＝离线</span>
          <el-button size="small" :loading="pruningAgents" @click="pruneOfflineAgents">清理离线登记</el-button>
        </div>
      </template>
      <el-alert v-if="!(monitor.agents || []).length" type="warning" :closable="false" show-icon style="margin-bottom:12px"
        title="还没有归档 Agent 登记：Farm 侧 Archive.Agent 未部署或未上报心跳。扫描进度 / 扫描历史在下方向可查看中心的记录。" />
      <el-alert v-if="!visibleAgents.length" type="info" :closable="false" show-icon style="margin-bottom:12px"
        v-show="(monitor.agents || []).length > 0"
        :title="agentFilter === 'alive'
          ? `当前没有在线 Agent（离线 ${offlineAgentCount} 个）。可切到「全部 / 离线」查看登记明细，或用右侧「清理离线登记」清掉历史演练留下的行。`
          : '没有符合当前过滤条件的 Agent。'" />
      <el-row v-if="visibleAgents.length" :gutter="16">
        <el-col v-for="ag in visibleAgents" :key="ag.agentId" :span="12" style="margin-bottom:16px">
          <el-card shadow="never" style="border:1px solid #ebeef5">
            <div style="display:flex;align-items:center;gap:8px;margin-bottom:8px">
              <el-tag :type="ag.alive ? 'success' : 'info'" size="small">{{ ag.alive ? '在线' : '离线' }}</el-tag>
              <!-- status=Online 与上面的心跳判定重复，只在异常状态（心跳中断/绑定不一致）时再标一个 -->
              <el-tag v-if="ag.status !== 'Online'" :type="agentStatusTag(ag.status)" size="small">{{ agentStatusText(ag.status) }}</el-tag>
              <b style="flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">{{ ag.machineName || ag.agentId }}</b>
              <span style="color:#909399;font-size:12px">{{ ag.agentId }} · v{{ ag.version }}</span>
            </div>
            <div style="color:#409eff;font-size:12px;margin-bottom:4px">
              绑定网站集（{{ agentSites(ag).length }}）：{{ agentSites(ag).join('、') || '未绑定网站集' }}
            </div>
            <div style="color:#909399;font-size:12px;margin-bottom:8px">
              最后心跳：{{ lastHeartbeatText(ag.lastHeartbeat) }}
            </div>

            <el-table :data="ag.workers" size="small" border style="width:100%">
              <el-table-column label="槽位" width="60" prop="slot" align="center" />
              <el-table-column label="状态" width="90">
                <template #default="{ row }">
                  <el-tag :type="workerStatusTag(row.status)" size="small">{{ workerStatusText(row.status) }}</el-tag>
                </template>
              </el-table-column>
              <el-table-column label="当前任务" min-width="120">
                <template #default="{ row }">
                  <span v-if="row.currentJobId">#{{ row.currentJobId }}</span>
                  <span v-else style="color:#c0c4cc">-</span>
                </template>
              </el-table-column>
              <el-table-column label="进度" min-width="140">
                <template #default="{ row }">
                  <el-progress v-if="workerPercent(row) != null" :percentage="workerPercent(row)!" :stroke-width="8" />
                  <el-progress v-else-if="row.status === 'Running'" :percentage="100" :stroke-width="8" :indeterminate="true" :duration="2" />
                  <span v-else style="color:#c0c4cc;font-size:12px">-</span>
                </template>
              </el-table-column>
              <el-table-column label="已处理" width="90">
                <template #default="{ row }">{{ fmtBytes(row.processedBytes) }}</template>
              </el-table-column>
              <el-table-column label="吞吐" width="100">
                <template #default="{ row }">{{ fmtBps(row.bytesPerSecond) }}</template>
              </el-table-column>
              <el-table-column label="成败" width="80" align="center">
                <template #default="{ row }">
                  <span style="color:#67c23a">{{ row.successCount }}</span>
                  <span v-if="row.failureCount" style="color:#f56c6c"> / {{ row.failureCount }}</span>
                  <span v-else style="color:#c0c4cc"> / 0</span>
                </template>
              </el-table-column>
            </el-table>

            <div v-if="agentSummary(ag)" style="display:flex;gap:16px;margin-top:8px;color:#606266;font-size:12px">
              <span>待执行 <b>{{ agentSummary(ag).pending }}</b></span>
              <span>执行中 <b style="color:#409eff">{{ agentSummary(ag).running }}</b></span>
              <span>已完成 <b style="color:#67c23a">{{ agentSummary(ag).completed }}</b></span>
              <span>失败 <b :style="{ color: agentSummary(ag).failed ? '#f56c6c' : '#606266' }">{{ agentSummary(ag).failed }}</b></span>
            </div>
          </el-card>
        </el-col>
      </el-row>

      <!-- 扫描水位/进度：按站点聚合成一行行小字（原先是按"策略×站点"铺一张表，噪声大且大量重复） -->
      <div v-if="scanProgressRows.length" style="margin-top:10px">
        <div style="color:#606266;font-size:12px;margin-bottom:4px">扫描进度（按站点）</div>
        <div v-for="row in scanProgressRows" :key="row.site" style="display:flex;gap:10px;align-items:center;font-size:12px;color:#606266;padding:2px 0">
          <el-tag size="small" :type="row.status === 'Failed' ? 'danger' : (row.status === 'Running' ? 'warning' : 'info')">
            {{ row.status === 'Idle' ? '空闲' : row.status === 'Running' ? '扫描中' : row.status === 'Failed' ? '失败' : row.status }}
          </el-tag>
          <span style="min-width:280px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap">{{ row.site }}</span>
          <span>本轮入队 <b>{{ row.queued }}</b></span>
          <span>最近完成 {{ row.lastScan ? lastHeartbeatText(row.lastScan) : '-' }}</span>
          <span v-if="row.error" style="color:#f56c6c">{{ row.error }}</span>
        </div>
      </div>

      <!-- 扫描历史：最近 N 轮（每台 Agent 每轮一个 run） -->
      <div v-if="scanRuns.length" style="margin-top:12px">
        <div style="color:#606266;font-size:12px;margin-bottom:4px">扫描历史（最近 {{ scanRuns.length }} 轮）</div>
        <el-table :data="scanRuns" size="small" border>
          <el-table-column label="完成时间" width="170">
            <template #default="{ row }">{{ lastHeartbeatText(row.finishedAt) }}</template>
          </el-table-column>
          <el-table-column label="站点" min-width="240" prop="siteUrl" show-overflow-tooltip />
          <el-table-column label="策略" min-width="160" prop="policyName" show-overflow-tooltip />
          <el-table-column label="候选" width="80" prop="candidates" align="center" />
          <el-table-column label="复核通过" width="90" prop="verified" align="center" />
          <el-table-column label="拒绝" width="70" prop="rejected" align="center" />
          <el-table-column label="入队" width="70" prop="queued" align="center" />
          <el-table-column label="待复核" width="80" prop="pending" align="center" />
          <el-table-column label="耗时" width="90">
            <template #default="{ row }">{{ row.seconds }}s</template>
          </el-table-column>
        </el-table>
      </div>
    </el-card>
  </div>
  <el-card v-else shadow="never" class="section-card">
    <el-empty description="正在读取任务监控（Agent 心跳 / 扫描进度 / 扫描历史）…" :image-size="80" />
  </el-card>

      <!-- PRD v3 R3：访问采集组件健康度（独立部署的采集组件：水位 / 可信起点 / 最近错误） -->
      <el-card v-if="accessHealth && accessHealth.collectors && accessHealth.collectors.length" shadow="never" class="section-card" style="margin-top:12px">
        <template #header><b>访问采集组件（独立部署）</b></template>
        <el-table :data="accessHealth.collectors" size="small" border>
          <el-table-column prop="collectorId" label="采集组件" min-width="160" />
          <el-table-column prop="source" label="数据源" width="90" />
          <el-table-column prop="siteUrl" label="站点" min-width="200" show-overflow-tooltip />
          <el-table-column label="水位(watermark)" width="180">
            <template #default="{ row }">{{ row.watermarkUtc ? new Date(row.watermarkUtc).toLocaleString('zh-CN') : '-' }}</template>
          </el-table-column>
          <el-table-column label="可信起点(trustedSince)" width="190">
            <template #default="{ row }">{{ row.trustedSinceUtc ? new Date(row.trustedSinceUtc).toLocaleString('zh-CN') : '未知（数据不足）' }}</template>
          </el-table-column>
          <el-table-column label="状态" width="100">
            <template #default="{ row }"><el-tag :type="collectorHealthy(row) ? 'success' : 'danger'" size="small">{{ collectorHealthy(row) ? '正常' : '异常' }}</el-tag></template>
          </el-table-column>
          <el-table-column prop="lastError" label="最近错误" min-width="160" show-overflow-tooltip />
        </el-table>
      </el-card>
        </div>
      </el-tab-pane>

      <!-- ==================== 归档策略 ==================== -->
      <el-tab-pane name="policies">
        <template #label>
          <span class="tab-label">
            <el-icon><Tickets /></el-icon>归档策略
            <el-tag v-if="policies.length" size="small" round class="tab-badge">{{ policies.length }}</el-tag>
          </span>
        </template>
        <div class="pane">
          <el-card shadow="never" class="section-card">
            <template #header>
              <div class="card-head">
                <span class="card-title">归档策略</span>
                <span class="card-sub">停用后 Agent 不再收到该策略、扫描与自动归档均跳过（安全回滚的第一步）</span>
              </div>
            </template>

            <div class="toolbar">
              <el-input v-model="policyKeyword" clearable class="search-input" placeholder="搜索策略名 / 站点 / 目录" @input="policyPage = 1">
                <template #prefix><el-icon><Search /></el-icon></template>
              </el-input>
              <el-button @click="loadPolicies"><el-icon><Refresh /></el-icon><span>刷新</span></el-button>
              <span class="card-sub">操作：扫描＝立即扫描候选；预估＝归档前 dry-run 预估命中</span>
              <div class="toolbar-right">
                <el-button @click="doAutoRun">立即执行自动归档</el-button>
                <el-button type="primary" @click="openCreate"><el-icon><Plus /></el-icon><span>新建归档策略</span></el-button>
              </div>
            </div>

            <el-table :data="pagedPolicies" size="small">
      <el-table-column prop="name" label="策略名称" min-width="140" show-overflow-tooltip />
      <el-table-column prop="scopeSiteUrl" label="Site 范围" min-width="160" show-overflow-tooltip />
      <el-table-column prop="folderPath" label="文件夹" min-width="140" show-overflow-tooltip />
      <el-table-column prop="lastModifiedDays" label="修改阈值(天)" width="100" align="center" />
      <el-table-column prop="minFileSizeMb" label="最小(MB)" width="90" align="center" />
      <el-table-column label="启用" width="76">
        <template #default="{ row }">
          <el-switch :model-value="row.enabled" size="small" inline-prompt active-text="启" inactive-text="停"
            @change="() => togglePolicyEnabled(row)" />
        </template>
      </el-table-column>
      <el-table-column label="模式 / 保留" width="110">
        <template #default="{ row }">
          <el-tag :type="policyMode(row).type">{{ policyMode(row).text }}</el-tag>
          <div style="color:#909399;font-size:12px">保留 {{ row.retentionDays || '永久' }}{{ row.retentionDays ? ' 天' : '' }}</div>
        </template>
      </el-table-column>
      <el-table-column label="命中/归档/失败" width="128" align="center">
        <template #default="{ row }">
          <span v-if="policyStats[row.id]">
            {{ policyStats[row.id].scanHitCount }} / {{ policyStats[row.id].archivedCount }} /
            <span :style="{ color: policyStats[row.id].failedCount ? '#f56c6c' : 'inherit' }">{{ policyStats[row.id].failedCount }}</span>
          </span>
          <span v-else style="color:#909399">-</span>
        </template>
      </el-table-column>
      <el-table-column label="最近扫描" width="140">
        <template #default="{ row }">
          <template v-if="policyStats[row.id]">
            <el-tag size="small" :type="policyStats[row.id].scanStatus === 'Failed' ? 'danger' : (policyStats[row.id].scanStatus === 'Running' ? 'warning' : 'info')">
              {{ policyStats[row.id].scanStatus }}
            </el-tag>
            <div style="color:#909399;font-size:12px">{{ fmtShortTime(policyStats[row.id].lastScanAt) }}</div>
          </template>
          <span v-else style="color:#909399">-</span>
        </template>
      </el-table-column>
      <el-table-column label="操作" width="196" fixed="right">
        <template #default="{ row }">
          <el-button size="small" type="primary" @click="doScan(row)">扫描</el-button>
          <el-button size="small" @click="doDryRun(row)">预估</el-button>
          <el-button size="small" @click="openEdit(row)">编辑</el-button>
        </template>
      </el-table-column>
    </el-table>
            <div class="pager" v-if="filteredPolicies.length > policyPageSize">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredPolicies.length"
                v-model:current-page="policyPage" v-model:page-size="policyPageSize" :page-sizes="[10, 20, 50]"
                @size-change="policyPage = 1" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <!-- ==================== 打开观测 ==================== -->
      <el-tab-pane name="open">
        <template #label><span class="tab-label"><el-icon><View /></el-icon>打开观测</span></template>
        <div class="pane">
          <!-- PRD v3 R10-4 / A19 / A20：打开观测（只读打开成功 / 权限拒绝 / 匿名拒绝 / 写尝试 + Top 文档），5s 轮询 -->
          <el-card shadow="never" class="section-card">
            <template #header>
              <div class="card-head">
                <span class="card-title">归档打开观测</span>
                <span class="card-sub">近 {{ openStats?.windowHours ?? 24 }} 小时 · 5 秒自动刷新 · 累计 {{ openStats?.totalAll ?? 0 }} 条</span>
              </div>
            </template>
    <el-row :gutter="16">
      <el-col :span="4"><el-statistic title="打开成功" :value="openStats?.allowed ?? 0" /></el-col>
      <el-col :span="4"><el-statistic title="无权限拒绝" :value="openStats?.deniedNoPermission ?? 0" /></el-col>
      <el-col :span="4"><el-statistic title="匿名拒绝" :value="openStats?.deniedAnonymous ?? 0" /></el-col>
      <el-col :span="4"><el-statistic title="写尝试(已拦)" :value="openStats?.writeAttempts ?? 0" /></el-col>
      <el-col :span="4"><el-statistic title="未知归档" :value="openStats?.notFound ?? 0" /></el-col>
      <el-col :span="4"><el-statistic title="错误" :value="openStats?.errors ?? 0" /></el-col>
    </el-row>
    <el-table v-if="openStats?.topDocs?.length" :data="openStats.topDocs" size="small" style="margin-top:12px"
      empty-text="窗口内暂无打开记录">
      <el-table-column prop="archiveId" label="Top 文档（archiveId）" min-width="240" show-overflow-tooltip />
      <el-table-column prop="count" label="次数" width="80" />
      <el-table-column prop="allowed" label="成功" width="80" />
      <el-table-column prop="denied" label="拒绝" width="80" />
      <el-table-column prop="writeAttempts" label="写尝试" width="90" />
      <el-table-column label="最近" width="180">
        <template #default="{ row }">{{ lastHeartbeatText(row.lastOccurredUtc) }}</template>
      </el-table-column>
    </el-table>
    <el-table v-if="openStats?.recent?.length" :data="openStats.recent" size="small" style="margin-top:8px" max-height="240">
      <el-table-column label="时间" width="180">
        <template #default="{ row }">{{ lastHeartbeatText(row.occurredUtc) }}</template>
      </el-table-column>
      <el-table-column prop="archiveId" label="归档" min-width="200" show-overflow-tooltip />
      <el-table-column prop="actor" label="用户" width="170" show-overflow-tooltip />
      <el-table-column prop="clientIp" label="客户端 IP" width="130" />
      <el-table-column prop="method" label="方法" width="90" />
      <el-table-column label="结果" width="150">
        <template #default="{ row }"><el-tag size="small" :type="openResultType(row.result)">{{ row.result }}</el-tag></template>
      </el-table-column>
    </el-table>
    <el-alert v-else type="info" :closable="false" title="窗口内暂无打开记录（未发生只读打开或写尝试）。" />
  </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>

    <!-- ==================== 弹窗（统一放页签外，任一页签都能打开） ==================== -->
    <!-- 存储设置（可编辑安全子集；加密密钥只读，仅服务器配置） -->
    <el-dialog v-model="settingsDialog" title="存储设置" width="600px">
      <el-form :model="settingsForm" label-width="140px">
        <el-form-item label="存储后端">
          <el-select v-model="settingsForm.backend" style="width:260px">
            <el-option label="Local（本地 / NAS / SMB 目录）" value="Local" />
            <el-option label="Azure Blob（云对象存储）" value="AzureBlob" />
          </el-select>
        </el-form-item>
        <el-form-item v-if="settingsForm.backend === 'Local'" label="存储根目录">
          <el-input v-model="settingsForm.storageRoot" placeholder="如 \\NAS01\sp-archive 或 D:\archive-store（留空＝用配置默认）" />
          <div style="color:#909399;font-size:12px;line-height:1.6;margin-top:4px">
            NAS / SMB 共享请用 UNC 路径，并仅把该共享的「共享权限 + NTFS 权限」授予<b>运行归档的服务账号</b>（中心服务 / Farm 侧 Archive.Agent 的登录账号）读写；
            按<b>最小权限</b>锁定，<b style="color:#e6a23c">切勿对 Everyone / 域用户开放</b>——归档内容是从 SharePoint 取出的冷数据，往往比在线内容更敏感。建议同时开启静态加密。
          </div>
        </el-form-item>
        <el-form-item v-else label="Azure 容器">
          <el-input v-model="settingsForm.azureContainer" placeholder="如 sp-archive（连接串为机密，仅服务器配置）" />
        </el-form-item>
        <el-form-item label="用户还原入口 URL">
          <el-input v-model="settingsForm.restoreUrlBase" placeholder="https://deployment.example.invalid/#/restore" />
          <div style="color:#909399;font-size:12px;line-height:1.6;margin-top:4px">
            写进归档占位的 <b>RestoreUrl</b>（旧版 <code>.url</code> 快捷方式的点击目标，也是前端「归档文件还原」页）。
            保存即生效，但只对<b>之后新归档</b>的文件生效，已有占位不回溯。
          </div>
        </el-form-item>
        <el-form-item label="只读打开入口 URL">
          <el-input v-model="settingsForm.openUrlBase" placeholder="http://192.0.2.3:5000/api/archive/open（留空＝用服务器配置默认）" />
          <div style="color:#909399;font-size:12px;line-height:1.6;margin-top:4px">
            写进归档占位的 <b>OpenUrl</b>：点占位后的只读打开入口（浏览器预览 / Office 协议链接 / WebDAV 取流都从这里进），
            必须是<b>用户端可达的中心地址</b>（写 <code>http://localhost:…</code> 只有服务器自己打得开）。
            保存即生效，同样只对<b>之后新归档</b>的文件生效。
          </div>
        </el-form-item>
        <el-form-item label="静态加密">
          <el-tag :type="settingsInfo?.encrypted ? 'success' : 'info'">
            {{ settingsInfo?.encrypted ? '已启用 (' + settingsInfo.encryptionAlgo + ')' : '未启用' }}
          </el-tag>
          <span style="color:#909399;font-size:12px;margin-left:8px">密钥仅服务器配置 Archive:EncryptionKey，页面不显示/不可改</span>
        </el-form-item>
        <el-alert type="warning" :closable="false" show-icon style="margin-top:4px">
          <template #title>
            <div>{{ settingsInfo?.restartNote }}</div>
            <div style="margin-top:4px">{{ settingsInfo?.encryptionNote }}</div>
          </template>
        </el-alert>
      </el-form>
      <template #footer>
        <el-button @click="settingsDialog = false">取消</el-button>
        <el-button type="primary" @click="submitSettings">保存</el-button>
      </template>
    </el-dialog>

    <!-- 选择归档目录：网站集 → 目录 树（Agent 采集，不要求先扫描；2026-09-19 现场口径对齐） -->
    <el-dialog v-model="folderPickerVisible" title="选择归档目录" width="820px">
      <div v-if="folderPickerLoading" style="padding:16px 0;text-align:center;color:#909399">正在读取网站集目录树…</div>
      <template v-else>
        <div style="display:flex;gap:8px;align-items:center;margin-bottom:8px">
          <el-input v-model="folderFilter" placeholder="按网站集/目录名过滤" clearable style="width:280px" />
          <span style="color:#909399;font-size:12px">
            网站集 {{ siteTree.length }} 个
            <template v-if="siteTreeUpdatedAt">· 目录树更新于 {{ lastHeartbeatText(siteTreeUpdatedAt) }}</template>
          </span>
        </div>
        <el-alert v-if="!siteTree.length" type="warning" :closable="false"
          title="还没有目录树数据：Agent 的目录树采集（SiteTree.Enabled）未开启或尚未跑完一轮。可先在下面手工填写目录路径。" />
        <el-tree v-else ref="folderTreeRef" :data="siteTree" node-key="path" :props="{ label: 'name', children: 'children' }"
          :filter-node-method="filterFolderNode" highlight-current default-expand-all
          style="max-height:420px;overflow:auto;border:1px solid #ebeef5;border-radius:4px;padding:6px">
          <template #default="{ data }">
            <span style="display:flex;align-items:center;gap:8px" @dblclick="pickFolder(data)">
              <span :style="{ fontWeight: data.isSite ? 600 : 400 }">{{ data.name }}</span>
              <span v-if="data.isSite" style="color:#c0c4cc;font-size:12px">{{ data.path }}</span>
            </span>
          </template>
        </el-tree>
        <div style="margin-top:8px;display:flex;align-items:center;gap:8px">
          <span style="color:#606266;font-size:12px">当前策略范围：</span>
          <el-tag v-if="form.folderPath" closable @close="clearFolderPath">{{ form.folderPath }}</el-tag>
          <el-tag v-else-if="form.scopeSiteUrl" closable type="warning" @close="form.scopeSiteUrl = ''">{{ form.scopeSiteUrl }}（整站）</el-tag>
          <span v-else style="color:#909399;font-size:12px">（未选择）</span>
        </div>
        <el-form-item label="目录" label-width="60px" style="margin-top:12px;margin-bottom:0">
          <el-input v-model="form.folderPath" placeholder="留空＝整个网站集；也可手工输入 server-relative 路径" />
        </el-form-item>
        <div style="color:#909399;font-size:12px;margin-top:8px">
          双击网站集节点＝归档整个网站集；双击目录节点＝只归档该目录。<b>不设条件时，整个所选目录（含子目录）都会被归档</b>；
          设了条件就只归档满足条件的文件。系统目录/表单目录、最近 7 天修改过的文件一律自动排除。
        </div>
      </template>
      <template #footer>
        <el-button @click="reloadSiteTree">重新读取目录树</el-button>
        <el-button @click="form.folderPath = ''">整个网站集</el-button>
        <el-button type="primary" @click="folderPickerVisible = false">确定</el-button>
      </template>
    </el-dialog>

  <!-- PRD v3 R1：策略 dry-run（保存/执行前预估命中） -->
  <el-dialog v-model="dryRunVisible" title="预估命中（dry-run）" width="680px">
    <div v-if="dryRunLoading" style="padding:16px 0;text-align:center;color:#909399">正在按当前条件复算…</div>
    <template v-else-if="dryRunResult">
      <el-descriptions :column="2" border size="small">
        <el-descriptions-item label="扫描候选">{{ dryRunResult.scanCandidates }}</el-descriptions-item>
        <el-descriptions-item label="预计命中">{{ dryRunResult.hit }}</el-descriptions-item>
        <el-descriptions-item label="因访问热度排除">{{ dryRunResult.accessRejected }}</el-descriptions-item>
        <el-descriptions-item label="数据不足（不自动归档）">{{ dryRunResult.accessInsufficient }}</el-descriptions-item>
        <el-descriptions-item label="预计容量">≈ {{ dryRunResult.estimatedGb }} GB</el-descriptions-item>
        <el-descriptions-item label="访问数据可信">
          <el-tag :type="dryRunResult.accessDataReliable ? 'success' : 'warning'">
            {{ dryRunResult.accessDataReliable ? '可信' : '数据不足' }}
          </el-tag>
          <span v-if="dryRunResult.accessDataTrustedSince" style="margin-left:8px;color:#909399;font-size:12px">
            自 {{ new Date(dryRunResult.accessDataTrustedSince).toLocaleString('zh-CN') }} 起
          </span>
        </el-descriptions-item>
      </el-descriptions>
      <el-alert style="margin-top:8px" type="info" :closable="false" :title="dryRunResult.note" />
      <el-table v-if="dryRunResult.samples && dryRunResult.samples.length" :data="dryRunResult.samples" size="small" style="margin-top:8px">
        <el-table-column prop="url" label="路径" min-width="260" show-overflow-tooltip />
        <el-table-column prop="fileLength" label="大小(B)" width="110" />
        <el-table-column prop="hitReason" label="命中原因" min-width="200" show-overflow-tooltip />
      </el-table>
    </template>
    <template #footer><el-button @click="dryRunVisible = false">关闭</el-button></template>
  </el-dialog>

  <!-- 新建/编辑归档策略 -->
  <el-dialog v-model="dialogVisible" :title="editingId ? '编辑归档策略' : '新建归档策略'" width="560px">
    <el-form :model="form" label-width="130px">
      <el-form-item label="策略名称" required><el-input v-model="form.name" placeholder="如：财务站点冷数据归档" /></el-form-item>
      <el-form-item label="Site 范围"><el-input v-model="form.scopeSiteUrl" placeholder="https://sp.contoso.local/sites/finance" /></el-form-item>
      <el-form-item label="文件夹(可空)">
        <el-input v-model="form.folderPath" placeholder="留空＝整站" style="width:280px" />
        <el-button size="small" style="margin-left:8px" @click="openFolderPicker">浏览网站集目录</el-button>
      </el-form-item>
      <el-form-item label="文档库(可空)"><el-input v-model="form.scopeListUrl" placeholder="如 /sites/x/Shared Documents，留空＝不限" /></el-form-item>
      <el-form-item label="最后修改超过(天)"><el-input-number v-model="form.lastModifiedDays" :min="0" :max="36500" /></el-form-item>
      <el-form-item label="创建超过(天)"><el-input-number v-model="form.createdDays" :min="0" :max="36500" /></el-form-item>
      <el-form-item label="最小文件(MB)"><el-input-number v-model="form.minFileSizeMb" :min="0" /></el-form-item>
      <el-form-item label="最大文件(MB)"><el-input-number v-model="form.maxFileSizeMb" :min="0" /><span style="color:#909399;margin-left:8px">0/空＝不限</span></el-form-item>
      <el-form-item label="最近未访问(天)">
        <el-input-number v-model="form.lastAccessDays" :min="0" :max="36500" />
        <span style="color:#909399;margin-left:8px">依赖访问采集；数据不足时不会自动归档</span>
      </el-form-item>
      <el-form-item label="访问统计窗口(天)"><el-input-number v-model="form.accessWindowDays" :min="1" :max="3650" /></el-form-item>
      <el-form-item label="窗口内次数上限"><el-input-number v-model="form.maxAccessCountInWindow" :min="0" /><span style="color:#909399;margin-left:8px">0＝仅零访问</span></el-form-item>
      <el-form-item label="仅从未访问">
        <el-switch v-model="form.neverAccessedOnly" />
        <span style="color:#909399;margin-left:8px">勾选后只归档完全没有访问记录的文件</span>
      </el-form-item>
      <el-form-item label="包含扩展名"><el-input v-model="form.includeExtensions" placeholder="如：.docx,.xlsx,.pdf（逗号分隔，可空）" /></el-form-item>
      <el-form-item label="排除路径"><el-input v-model="form.excludePaths" placeholder="逗号分隔，可空" /></el-form-item>
      <el-form-item label="执行窗口"><el-input v-model="form.scheduleWindow" placeholder="如 22:00-06:00（可空＝全天）" /></el-form-item>
      <el-form-item label="占位模式">
        <el-select v-model="form.placeholderMode" style="width:220px">
          <el-option label="保原名占位（只读代理，推荐）" value="ReadOnlyProxy" />
          <el-option label="按需水合（打开时先还原）" value="RecallOnly" />
          <el-option label="旧版 .url 快捷方式（兼容）" value="RestorePage" />
        </el-select>
      </el-form-item>
      <el-form-item label="只读在线打开">
        <el-switch v-model="form.onlineOpenEnabled" />
        <span style="color:#909399;margin-left:8px">归档后仍可在线/WebDAV 只读打开</span>
      </el-form-item>
      <el-form-item label="保留期(天)"><el-input-number v-model="form.retentionDays" :min="0" /><span style="color:#909399;margin-left:8px">0/空＝永久</span></el-form-item>
      <el-form-item label="到期处置">
        <el-select v-model="form.dispositionAction" style="width:200px">
          <el-option label="仅标记到期（需再审批）" value="None" />
          <el-option label="到期自动删除" value="Delete" />
        </el-select>
      </el-form-item>
      <el-form-item label="归档前需审批">
        <el-switch v-model="form.requireApproval" :disabled="form.autoArchive" />
        <span style="color:#909399;font-size:12px;margin-left:8px">关闭＝扫描即“已审批”，省掉人工审批（仍需点“归档”触发删源）</span>
      </el-form-item>
      <el-form-item label="自动归档">
        <el-switch v-model="form.autoArchive" @change="onAutoArchiveChange" />
        <span style="color:#909399;font-size:12px;margin-left:8px">开启＝后台定时自动“免审批→归档→删源”，零点击</span>
        <el-alert v-if="form.autoArchive" type="warning" :closable="false" show-icon style="margin-top:6px">
          <template #title>命中该策略的冷数据将被<b>自动归档并删除源文件</b>（保留占位快捷方式）。已隐含免审批；护栏：每轮限额、保护文件自动排除、SHA256 校验通过后才删源、全程审计。请确认范围/阈值无误。</template>
        </el-alert>
      </el-form-item>
      <el-form-item label="策略启用">
        <el-switch v-model="form.enabled" />
        <span style="color:#909399;font-size:12px;margin-left:8px">停用＝Agent 不再收到该策略，扫描与自动归档都跳过（安全回滚的第一步）</span>
      </el-form-item>
    </el-form>
    <template #footer>
      <el-button @click="dialogVisible = false">取消</el-button>
      <el-button type="primary" @click="submitPolicy">{{ editingId ? '保存' : '创建' }}</el-button>
    </template>
  </el-dialog>
  </div>
</template>

<style scoped>
/* 页签化后的整体版式：页头 + 页签栏（白底卡片）+ 每个页签内部自成一个紧凑面板 */
.archive-page { display: flex; flex-direction: column; gap: 12px; }

.page-head {
  display: flex; align-items: center; justify-content: space-between; gap: 16px;
  padding: 16px 20px; background: linear-gradient(135deg, #ffffff 0%, #f2f7ff 100%);
  border: 1px solid #ebeef5; border-radius: 12px;
}
.head-title { display: flex; align-items: center; gap: 8px; font-size: 18px; font-weight: 700; color: #1f2d3d; }
.head-icon { color: #409eff; font-size: 20px; }
.head-sub { margin-top: 6px; font-size: 12px; color: #909399; line-height: 1.6; }
.head-actions { display: flex; gap: 8px; flex-shrink: 0; }

.archive-tabs :deep(.el-tabs__header) {
  margin: 0 0 12px; padding: 2px 16px 0;
  background: #fff; border: 1px solid #ebeef5; border-radius: 12px;
}
.archive-tabs :deep(.el-tabs__nav-wrap::after) { background-color: transparent; }
.archive-tabs :deep(.el-tabs__item) { height: 48px; line-height: 48px; font-size: 14px; color: #606266; }
.archive-tabs :deep(.el-tabs__item.is-active) { font-weight: 600; }
.archive-tabs :deep(.el-tabs__active-bar) { height: 3px; border-radius: 3px 3px 0 0; }
.tab-label { display: inline-flex; align-items: center; gap: 6px; }
.tab-badge { margin-left: 2px; }

.pane { display: flex; flex-direction: column; gap: 12px; }

.stat-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; }
.stat-card {
  display: flex; align-items: center; gap: 14px; padding: 16px 18px;
  background: #fff; border: 1px solid #ebeef5; border-radius: 12px;
}
.stat-icon { display: flex; align-items: center; justify-content: center; width: 44px; height: 44px; border-radius: 12px; font-size: 20px; }
.stat-icon.blue { background: #ecf5ff; color: #409eff; }
.stat-icon.indigo { background: #eef1ff; color: #5b6ce0; }
.stat-icon.green { background: #f0f9eb; color: #67c23a; }
.stat-icon.orange { background: #fdf6ec; color: #e6a23c; }
.stat-value { font-size: 22px; font-weight: 700; line-height: 1.2; color: #1f2d3d; }
.stat-value small { font-size: 12px; font-weight: 400; color: #909399; }
.stat-label { margin-top: 2px; font-size: 12px; color: #909399; }

.chip-row { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; }
.chip {
  display: inline-flex; align-items: center; gap: 6px; padding: 6px 14px;
  font-size: 13px; color: #606266; background: #fff;
  border: 1px solid #ebeef5; border-radius: 999px; cursor: pointer; transition: all .2s;
}
.chip:hover { border-color: #409eff; color: #409eff; }
.chip b { font-weight: 600; }
.chip.static { cursor: default; background: #fafafa; }
.chip.static:hover { border-color: #ebeef5; color: #909399; }

.section-card { border-radius: 12px; }
.card-head { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
.card-title { font-size: 15px; font-weight: 600; color: #1f2d3d; }
.card-sub { font-size: 12px; color: #909399; }

.toolbar { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-bottom: 12px; }
.search-input { width: 320px; }
.status-select { width: 150px; }
.toolbar-right { display: flex; gap: 8px; margin-left: auto; }
.pager { display: flex; justify-content: flex-end; margin-top: 12px; }

@media (max-width: 1400px) {
  .stat-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
}
</style>
