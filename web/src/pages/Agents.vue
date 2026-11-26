<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { fetchAgents, fetchAgentModules, setAgentModule } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { ageMinutes, fmtShort } from '@/utils/time'

const items = ref<any[]>([])
const loading = ref(false)
const modulesVisible = ref(false)
const modules = ref<any[]>([])
const moduleNode = ref<any>(null)
const moduleReason = ref('')
const saving = ref(false)
const modeOptions = [
  { value: 'Inherit', label: '跟随本地' },
  { value: 'Enabled', label: '强制开启' },
  { value: 'Disabled', label: '强制关闭' }
]

// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('agents')
const keyword = ref('')
const page = ref(1)
const pageSize = ref(20)
const drainKeyword = ref('')
const drainPage = ref(1)
const drainPageSize = ref(20)
const drainOnlyTelemetry = ref(true)

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return items.value
  return items.value.filter((a: any) =>
    `${a.serverName} ${a.serverRole} ${a.agentId} ${a.siteUrl} ${a.status}`.toLowerCase().includes(k))
})
const paged = computed(() => filtered.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))

const drainRows = computed(() => {
  const k = drainKeyword.value.trim().toLowerCase()
  let rows = items.value
  if (drainOnlyTelemetry.value) rows = rows.filter((a: any) => hasTelemetry(a))
  if (k) rows = rows.filter((a: any) => `${a.serverName} ${a.agentId} ${drainState(a)}`.toLowerCase().includes(k))
  return rows
})
const pagedDrain = computed(() => drainRows.value.slice((drainPage.value - 1) * drainPageSize.value, drainPage.value * drainPageSize.value))

// 存活判定按**心跳时效**而不是库里的 status 字段：agent 掉了以后 status 会一直停在
// 最后一次上报的值（现场就有 6 月心跳、status=Healthy 的历史节点在冒充在线）。
const STALE_AFTER_MINUTES = 10
function isAlive(row: any) { return ageMinutes(row.lastHeartbeat) <= STALE_AFTER_MINUTES }
function livenessLabel(row: any) {
  if (!row.lastHeartbeat) return '无心跳'
  return isAlive(row) ? '在线' : '心跳过期'
}
function livenessType(row: any) {
  if (!row.lastHeartbeat) return 'info'
  return isAlive(row) ? 'success' : 'danger'
}
const offlineCount = computed(() => items.value.filter((a: any) => !isAlive(a)).length)
const catchingUpCount = computed(() => items.value.filter((a: any) => drainState(a) === '追赶中' || drainState(a) === '补传中').length)
const backpressureCount = computed(() => items.value.filter((a: any) => a.agentResourceLimited).length)

function sourceTag(src?: string) {
  if (src === 'Web') return 'success'
  if (src === 'Local') return 'info'
  if (src === 'LocalLocked' || src === 'LocalControlOnly') return 'danger'
  return 'info'
}
function stateTag(state?: string) {
  if (state === 'Running') return 'success'
  if (state === 'Disabled') return 'info'
  if (state === 'PermissionDenied' || state === 'Failed') return 'danger'
  return 'warning'
}
/** 模块健康明细里的时间列（UTC → 本地短格式；空值显示 '-'） */
function shortTime(value?: string | null) { return value ? fmtShort(value) : '-' }
async function openModules(row: any) {
  moduleNode.value = row
  moduleReason.value = ''
  modulesVisible.value = true
  await loadModules()
}
async function loadModules() {
  if (!moduleNode.value) return
  const data = await fetchAgentModules(moduleNode.value.id)
  modules.value = data.items
  moduleNode.value = { ...moduleNode.value, ...data }
}
async function saveModule(mod: any) {
  if (!moduleReason.value.trim()) { alert('请填写修改原因（审计要求）'); return }
  saving.value = true
  try {
    await setAgentModule(moduleNode.value.id, mod.moduleKey, {
      remoteOverrideMode: mod.remoteOverrideMode,
      reason: moduleReason.value.trim(),
      expectedVersion: moduleNode.value.desiredConfigVersion
    })
    moduleReason.value = ''
    await loadModules()
  } finally { saving.value = false }
}
async function load() {
  if (loading.value) return
  loading.value = true
  try { items.value = (await fetchAgents()).items }
  catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
function tagType(s?: string) { return s === 'Online' ? 'success' : s === 'Offline' ? 'danger' : 'warning' }
function formatBytes(value?: number | null) {
  if (value == null) return '-'
  if (value < 1024) return `${value} B`
  if (value < 1024 ** 2) return `${(value / 1024).toFixed(1)} KiB`
  if (value < 1024 ** 3) return `${(value / 1024 ** 2).toFixed(1)} MiB`
  return `${(value / 1024 ** 3).toFixed(2)} GiB`
}
function formatLag(value?: number | null) {
  if (value == null) return '-'
  if (value < 60) return `${value}s`
  if (value < 3600) return `${Math.floor(value / 60)}m ${value % 60}s`
  return `${Math.floor(value / 3600)}h ${Math.floor(value % 3600 / 60)}m`
}
/** 心跳时间：API 返回的是无时区后缀的 UTC → 统一按 UTC 解析再本地化（见 utils/time.ts） */
const fmtHeartbeat = fmtShort
function hasTelemetry(row: any) { return row.iisUnreadBytes != null || row.ulsUnreadBytes != null }
function drainState(row: any) {
  if (!hasTelemetry(row)) return '无遥测'
  if (row.agentResourceLimited) return '内存回压'
  if ((row.iisUnreadBytes ?? 0) > 0 || (row.ulsUnreadBytes ?? 0) > 0) return '追赶中'
  if ((row.spoolBatchCount ?? 0) > 0) return '补传中'
  return '已追平'
}
function drainTag(row: any) {
  const state = drainState(row)
  return state === '已追平' ? 'success' : state === '无遥测' ? 'info' : state === '内存回压' ? 'danger' : 'warning'
}
let refreshTimer: number | undefined
onMounted(() => {
  load()
  refreshTimer = window.setInterval(load, 30_000)
})
onUnmounted(() => { if (refreshTimer) window.clearInterval(refreshTimer) })
</script>

<template>
  <PageShell fill title="Agent 管理" icon="Connection"
    sub="按服务器/角色/绑定网站集/状态查看 Agent；日志采集进度单独一页签；每 30 秒自动刷新">
    <template #actions>
      <el-button :loading="loading" size="small" @click="load">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs">
      <el-tab-pane name="agents">
        <template #label>
          <span class="ps-tab-label">Agent 列表
            <el-tag v-if="offlineCount > 0" size="small" round type="warning" class="ps-tab-badge">{{ offlineCount }} 离线</el-tag>
            <el-tag v-else size="small" round type="success" class="ps-tab-badge">{{ items.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="keyword" clearable class="ps-search" placeholder="搜索服务器 / 角色 / Agent ID / 绑定网站集 / 状态" @input="page = 1" />
              <div class="ps-toolbar-right"><span class="ps-card-sub">共 {{ filtered.length }} 条</span></div>
            </div>
            <el-table :data="paged" v-loading="loading">
              <el-table-column prop="serverName" label="服务器" min-width="140" />
              <el-table-column prop="serverRole" label="角色" width="90" />
              <el-table-column prop="agentId" label="Agent ID" min-width="150" />
              <el-table-column label="绑定网站集" min-width="180" show-overflow-tooltip>
                <template #default="{ row }">
                  <span v-if="row.siteUrl" style="font-family:Consolas,monospace;font-size:12px">{{ row.siteUrl }}</span>
                  <span v-else-if="row.serverRole === 'ARCHIVE'" style="color:#e6a23c">未绑定</span>
                  <span v-else style="color:#c0c4cc">-</span>
                </template>
              </el-table-column>
              <el-table-column label="状态" width="110">
                <template #default="{ row }">
                  <el-tooltip :content="`库内状态=${row.status ?? '-'}；最近心跳=${row.lastHeartbeat ?? '-'}`" placement="top">
                    <el-tag :type="livenessType(row)">{{ livenessLabel(row) }}</el-tag>
                  </el-tooltip>
                </template>
              </el-table-column>
              <el-table-column label="日志进度" width="110">
                <template #default="{ row }"><el-tag :type="drainTag(row)">{{ drainState(row) }}</el-tag></template>
              </el-table-column>
              <el-table-column prop="agentVersion" label="版本" width="90" />
              <el-table-column label="最近心跳" width="170">
                <template #default="{ row }">{{ fmtHeartbeat(row.lastHeartbeat) }}</template>
              </el-table-column>
              <el-table-column label="模块" width="110" fixed="right">
                <template #default="{ row }">
                  <el-button size="small" @click="openModules(row)">模块开关</el-button>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filtered.length"
                v-model:current-page="page" v-model:page-size="pageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="drain">
        <template #label>
          <span class="ps-tab-label">日志采集进度
            <el-tag v-if="backpressureCount > 0" size="small" round type="danger" class="ps-tab-badge">{{ backpressureCount }} 回压</el-tag>
            <el-tag v-else-if="catchingUpCount > 0" size="small" round type="warning" class="ps-tab-badge">{{ catchingUpCount }} 追赶</el-tag>
            <el-tag v-else size="small" round type="success" class="ps-tab-badge">已追平</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">采集进度</span>
                <span class="ps-card-sub">未读字节/游标延迟越小越好｜追赶中＝正在消费日志，补传中＝本地 spool 有积压，内存回压＝Agent 主动限速</span>
              </div>
            </template>
            <div class="ps-toolbar">
              <el-input v-model="drainKeyword" clearable class="ps-search" placeholder="搜索服务器 / Agent ID / 进度状态" @input="drainPage = 1" />
              <el-checkbox v-model="drainOnlyTelemetry" style="margin-left:4px" @change="drainPage = 1">只看有遥测的节点</el-checkbox>
              <div class="ps-toolbar-right"><span class="ps-card-sub">共 {{ drainRows.length }} 个节点</span></div>
            </div>
            <el-table :data="pagedDrain" v-loading="loading">
              <el-table-column prop="serverName" label="服务器" min-width="140" />
              <el-table-column prop="agentId" label="Agent ID" min-width="140" />
              <el-table-column label="进度" width="110">
                <template #default="{ row }"><el-tag :type="drainTag(row)">{{ drainState(row) }}</el-tag></template>
              </el-table-column>
              <el-table-column label="IIS 未读 / 延迟" min-width="145">
                <template #default="{ row }">
                  <div>{{ formatBytes(row.iisUnreadBytes) }}</div>
                  <div class="metric-sub">{{ formatLag(row.iisCursorLagSeconds) }}</div>
                </template>
              </el-table-column>
              <el-table-column label="ULS 未读 / 延迟" min-width="145">
                <template #default="{ row }">
                  <div>{{ formatBytes(row.ulsUnreadBytes) }}</div>
                  <div class="metric-sub">{{ formatLag(row.ulsCursorLagSeconds) }}</div>
                </template>
              </el-table-column>
              <el-table-column label="待补传 spool" min-width="130">
                <template #default="{ row }">
                  <div>{{ row.spoolBatchCount == null ? '-' : `${row.spoolBatchCount} 批` }}</div>
                  <div class="metric-sub">{{ formatBytes(row.spoolBytes) }}</div>
                </template>
              </el-table-column>
              <el-table-column label="累计扫描行" min-width="150">
                <template #default="{ row }">
                  <div>IIS {{ row.iisLinesProcessed == null ? '-' : Number(row.iisLinesProcessed).toLocaleString() }}</div>
                  <div class="metric-sub">ULS {{ row.ulsLinesProcessed == null ? '-' : Number(row.ulsLinesProcessed).toLocaleString() }}</div>
                </template>
              </el-table-column>
              <el-table-column label="Agent CPU / 内存" min-width="150">
                <template #default="{ row }">
                  <span v-if="row.agentCpuPercent != null">{{ Number(row.agentCpuPercent).toFixed(1) }}% / {{ row.agentPrivateMemoryMb }} MiB</span>
                  <span v-else>-</span>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="drainRows.length"
                v-model:current-page="drainPage" v-model:page-size="drainPageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>

    <el-dialog v-model="modulesVisible" width="880px" :title="`模块开关 — ${moduleNode?.serverName ?? ''}（${moduleNode?.agentId ?? ''}）`">
      <template v-if="moduleNode">
        <el-alert type="info" :closable="false" style="margin-bottom: 12px">
          配置版本：期望 <b>{{ moduleNode.desiredConfigVersion }}</b> / 已应用
          <b>{{ moduleNode.appliedConfigVersion ?? '-' }}</b>
          ｜ 更新于 {{ moduleNode.lastConfigUpdatedAt ?? '-' }}；Agent 约 30 秒内拉取生效，无需重启服务
        </el-alert>
        <el-input v-model="moduleReason" placeholder="修改原因（必填，写入审计）" style="margin-bottom: 12px" />
        <el-table :data="modules" v-loading="saving" max-height="420">
          <el-table-column prop="moduleKey" label="模块" min-width="150" />
          <el-table-column prop="displayName" label="说明" min-width="160" />
          <el-table-column label="类型" width="80">
            <template #default="{ row }"><el-tag size="small" :type="row.isCore ? 'primary' : 'info'">{{ row.isCore ? 'Core' : '低频' }}</el-tag></template>
          </el-table-column>
          <el-table-column label="本地" width="80">
            <template #default="{ row }">{{ row.localEnabled == null ? '-' : (row.localEnabled ? '开' : '关') }}</template>
          </el-table-column>
          <el-table-column label="来源" width="120">
            <template #default="{ row }"><el-tag size="small" :type="sourceTag(row.configSource)">{{ row.configSource ?? '-' }}</el-tag></template>
          </el-table-column>
          <el-table-column label="运行状态" width="130">
            <template #default="{ row }">
              <el-tag size="small" :type="stateTag(row.runtimeState)">{{ row.runtimeState ?? '-' }}</el-tag>
              <div v-if="row.lastErrorCode" class="metric-sub">{{ row.lastErrorCode }}</div>
            </template>
          </el-table-column>
          <!-- 2026-09-23：中心此前把 Agent 上报的"最近成功/连续失败/下次重试"丢掉了，页面上只剩开关。
               这几列是排障用的：模块坏了要能当场看出什么时候最后一次成功、失败了几次、下次什么时候重试。 -->
          <el-table-column label="最近成功" width="110">
            <template #default="{ row }">
              <span :class="{ 'metric-warn': !row.lastSuccessUtc }">{{ shortTime(row.lastSuccessUtc) }}</span>
            </template>
          </el-table-column>
          <el-table-column label="连续失败" width="90">
            <template #default="{ row }">
              <span :class="{ 'metric-warn': (row.consecutiveFailures ?? 0) > 0 }">{{ row.consecutiveFailures ?? 0 }}</span>
            </template>
          </el-table-column>
          <el-table-column label="下次重试" width="110">
            <template #default="{ row }">
              <span :class="{ 'metric-warn': (row.consecutiveFailures ?? 0) > 0 }">{{ shortTime(row.nextAttemptUtc) }}</span>
            </template>
          </el-table-column>
          <el-table-column label="中心期望（三态）" width="130">
            <template #default="{ row }">
              <el-select v-model="row.remoteOverrideMode" size="small">
                <el-option v-for="o in modeOptions" :key="o.value" :label="o.label" :value="o.value" />
              </el-select>
            </template>
          </el-table-column>
          <el-table-column label="操作" width="90">
            <template #default="{ row }">
              <el-button size="small" type="primary" :loading="saving" @click="saveModule(row)">保存</el-button>
            </template>
          </el-table-column>
        </el-table>
        <div v-if="!modules.length" style="padding: 12px 0; color: var(--el-text-color-secondary)">
          该节点尚无模块数据（Agent 未心跳或未安装采集模块）。
        </div>
      </template>
    </el-dialog>
  </PageShell>
</template>

<style scoped>
.metric-sub { color: var(--el-text-color-secondary); font-size: 12px; margin-top: 3px; }
</style>
