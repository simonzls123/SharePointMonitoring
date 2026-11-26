<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, shallowRef, watch } from 'vue'
import * as echarts from 'echarts'
import { fetchServerPerformance, fetchHealthErrors } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import MetricHelp from '@/components/MetricHelp.vue'
import { fmtDateTime, fmtShort } from '@/utils/time'

const withinMinutes = ref(1440)
const errorMinutes = ref(4320)
const serverId = ref<number | undefined>()
const source = ref('all')
const includeMonitorable = ref(false)
const keyword = ref('')
const page = ref(1)
const pageSize = 50
const performance = ref<any>({ latest: [], trend: [], appPools: [], services: [] })
const errors = ref<any>({ summary: {}, items: [], total: 0 })
const loading = ref(false)
const chartRef = ref<HTMLDivElement>()
const chart = shallowRef<echarts.ECharts>()
const selectedServer = computed(() => serverId.value || performance.value.latest?.[0]?.serverId)

// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('perf')
const perfKeyword = ref('')
const perfStatus = ref('')
const perfPage = ref(1)
const perfPageSize = ref(20)
const poolKeyword = ref('')
const serviceKeyword = ref('')

const perfRows = computed(() => {
  const k = perfKeyword.value.trim().toLowerCase()
  const all = performance.value?.latest ?? []
  let rows = k ? all.filter((s: any) => `${s.serverName} ${s.status}`.toLowerCase().includes(k)) : all
  if (perfStatus.value === 'abnormal') rows = rows.filter((s: any) => s.isStale || s.status !== 'Green')
  if (perfStatus.value === 'normal') rows = rows.filter((s: any) => !s.isStale && s.status === 'Green')
  return rows
})
const pagedPerfRows = computed(() => perfRows.value.slice((perfPage.value - 1) * perfPageSize.value, perfPage.value * perfPageSize.value))
const staleCount = computed(() => (performance.value?.latest ?? []).filter((s: any) => s.isStale || s.status !== 'Green').length)
const errorCount = computed(() => errors.value?.total || 0)
const poolRows = computed(() => {
  const k = poolKeyword.value.trim().toLowerCase()
  const all = performance.value?.appPools ?? []
  return k ? all.filter((p: any) => `${p.name} ${p.state}`.toLowerCase().includes(k)) : all
})
const serviceRows = computed(() => {
  const k = serviceKeyword.value.trim().toLowerCase()
  const all = performance.value?.services ?? []
  return k ? all.filter((s: any) => `${s.displayName} ${s.serviceName} ${s.status}`.toLowerCase().includes(k)) : all
})

async function loadPerformance() {
  const data = await fetchServerPerformance({ withinMinutes: withinMinutes.value, serverId: serverId.value })
  performance.value = data
  await nextTick(); renderChart()
}
async function loadErrors() {
  errors.value = await fetchHealthErrors({ source: source.value, withinMinutes: errorMinutes.value, serverId: serverId.value,
    keyword: keyword.value || undefined, includeMonitorable: includeMonitorable.value, page: page.value, pageSize })
}
async function load() {
  loading.value = true
  try { await Promise.all([loadPerformance(), loadErrors()]) }
  finally { loading.value = false }
}
function renderChart() {
  if (!chartRef.value) return
  chart.value ??= echarts.init(chartRef.value)
  const rows = (performance.value.trend || []).filter((x: any) => x.serverId === selectedServer.value)
  chart.value.setOption({
    tooltip: { trigger: 'axis' }, legend: { data: ['CPU %', '可用内存 %', '最小磁盘剩余 %', 'ASP.NET 排队'] },
    grid: { left: 55, right: 55, top: 45, bottom: 55 },
    xAxis: { type: 'category', data: rows.map((x: any) => new Date(x.collectTime).toLocaleTimeString()), axisLabel: { rotate: 35 } },
    yAxis: [{ type: 'value', min: 0, max: 100, name: '%' }, { type: 'value', min: 0, name: '队列' }],
    series: [
      { name: 'CPU %', type: 'line', showSymbol: false, data: rows.map((x: any) => x.cpuPercent) },
      { name: '可用内存 %', type: 'line', showSymbol: false, data: rows.map((x: any) => x.memoryAvailablePercent) },
      { name: '最小磁盘剩余 %', type: 'line', showSymbol: false, data: rows.map((x: any) => x.diskFreePercentMin) },
      { name: 'ASP.NET 排队', type: 'bar', yAxisIndex: 1, data: rows.map((x: any) => x.aspnetRequestsQueued), itemStyle: { color: '#e6a23c' } }
    ]
  })
}
function statusType(v?: string) { return v === 'Red' ? 'danger' : v === 'Yellow' ? 'warning' : v === 'Stale' ? 'info' : 'success' }
function statusLabel(v?: string) {
  return v === 'Stale' ? '数据过期' : v === 'Green' ? '正常' : v === 'Yellow' ? '注意' : v === 'Red' ? '异常' : (v ?? '-')
}
function severityType(v?: string) { return v === 'Critical' || v === 'Error' ? 'danger' : v === 'Info' ? 'info' : 'warning' }
function severityLabel(v?: string) { return ({ Critical: '严重', Error: '错误', Warning: '警告', Info: '运行信息' } as Record<string, string>)[v ?? ''] ?? (v ?? '-') }
// 时间统一按 UTC 解析再本地化（API 不带时区后缀，直接 new Date 会整体差一个时区）
const fmtTime = fmtDateTime
function fmtInt(v?: number) { return Number(v || 0).toLocaleString() }
function changePage(v: number) { page.value = v; loadErrors() }
function searchErrors() { page.value = 1; loadErrors() }

watch([withinMinutes, serverId], load)
watch(source, searchErrors)
watch(selectedServer, () => nextTick(renderChart))
// 页签切回「性能趋势」时容器尺寸才有效，重算一次，否则图表宽度可能是 0
watch(tab, () => nextTick(() => chart.value?.resize()))
onMounted(load)
onUnmounted(() => chart.value?.dispose())
</script>

<template>
  <PageShell fill title="服务器性能与错误" icon="Monitor"
    sub="性能采样（CPU/内存/磁盘/ASP.NET 队列）、趋势、应用池/服务与统一错误中心（IIS·ULS·EventLog）分页签查看">
    <template #actions>
      <el-select v-model="withinMinutes" size="small" style="width:140px">
        <el-option :value="60" label="性能近 1 小时" /><el-option :value="1440" label="性能近 24 小时" /><el-option :value="4320" label="性能近 3 天" />
      </el-select>
      <el-select v-model="serverId" clearable placeholder="全部服务器" size="small" style="width:170px">
        <el-option v-for="s in performance.latest" :key="s.serverId" :value="s.serverId" :label="s.serverName" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs" v-loading="loading">
      <el-tab-pane name="perf">
        <template #label>
          <span class="ps-tab-label">服务器性能
            <el-tag v-if="staleCount > 0" size="small" round type="warning" class="ps-tab-badge">{{ staleCount }} 异常/过期</el-tag>
            <el-tag v-else size="small" round type="success" class="ps-tab-badge">{{ perfRows.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="perfKeyword" clearable class="ps-search" placeholder="搜索服务器名 / 状态" @input="perfPage = 1" />
              <el-select v-model="perfStatus" clearable placeholder="全部状态" size="small" style="width:150px" @change="perfPage = 1">
                <el-option value="abnormal" label="只看异常/过期" /><el-option value="normal" label="只看正常" />
              </el-select>
              <div class="ps-toolbar-right"><span class="ps-card-sub">共 {{ perfRows.length }} 个节点 · 每 30 秒自动刷新</span></div>
            </div>
            <el-table :data="pagedPerfRows" size="small" empty-text="暂无性能采样">
              <el-table-column label="状态" width="90"><template #default="{ row }"><el-tag :type="statusType(row.status)">{{ statusLabel(row.status) }}</el-tag></template></el-table-column>
              <el-table-column prop="serverName" label="服务器" min-width="150" show-overflow-tooltip />
              <el-table-column prop="cpuPercent" label="CPU %" width="90" sortable />
              <el-table-column prop="processorQueueLength" label="CPU 队列" width="95" />
              <el-table-column prop="memoryAvailableMb" label="可用内存 MB" width="120" sortable />
              <el-table-column prop="memoryAvailablePercent" label="可用内存 %" width="110" />
              <el-table-column prop="diskFreePercentMin" label="磁盘最小剩余 %" width="130" sortable />
              <el-table-column prop="iisCurrentConnections" label="IIS 连接" width="95" />
              <el-table-column prop="aspnetRequestsQueued" label="ASP.NET 排队" width="115" />
              <el-table-column prop="aspnetRequestWaitTimeMs" label="等待 ms" width="100" />
              <el-table-column label="采样时间" width="150">
                <template #default="{ row }">
                  <el-tooltip :content="fmtTime(row.collectTime)" placement="top">
                    <span>{{ fmtShort(row.collectTime) }}{{ row.isStale ? '（过期）' : '' }}</span>
                  </el-tooltip>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="perfRows.length"
                v-model:current-page="perfPage" v-model:page-size="perfPageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="trend">
        <template #label><span class="ps-tab-label">性能趋势</span></template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">性能趋势</span>
                <span class="ps-card-sub">
                  {{ performance.latest?.find((x:any) => x.serverId === selectedServer)?.serverName || '暂无服务器' }}
                  · 时间窗与服务器取顶部「性能近 X / 全部服务器」筛选
                </span>
              </div>
            </template>
            <div ref="chartRef" class="ps-chart-fill" style="min-height:360px" />
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="runtime">
        <template #label>
          <span class="ps-tab-label">应用池与服务
            <el-tag size="small" round class="ps-tab-badge">{{ poolRows.length + serviceRows.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <div class="ps-split" style="flex:1 1 auto; min-height:0">
            <el-card class="ps-card">
              <template #header>
                <div class="ps-card-head">
                  <span class="ps-card-title">IIS 应用池</span>
                  <el-input v-model="poolKeyword" clearable size="small" placeholder="搜索应用池" style="width:180px;margin-left:auto" />
                </div>
              </template>
              <el-table :data="poolRows" size="small" empty-text="暂无应用池采样">
                <el-table-column prop="name" label="应用池" min-width="180" show-overflow-tooltip />
                <el-table-column label="状态" width="90">
                  <template #default="{ row }"><el-tag :type="row.state === 'Started' ? 'success' : 'danger'">{{ row.state }}</el-tag></template>
                </el-table-column>
                <el-table-column prop="processId" label="PID" width="80" />
                <el-table-column prop="unplannedRecycleCount24h" label="24h 非计划回收" width="140" sortable />
              </el-table>
            </el-card>
            <el-card class="ps-card">
              <template #header>
                <div class="ps-card-head">
                  <span class="ps-card-title">关键 Windows 服务</span>
                  <el-input v-model="serviceKeyword" clearable size="small" placeholder="搜索服务" style="width:180px;margin-left:auto" />
                </div>
              </template>
              <el-table :data="serviceRows" size="small" empty-text="暂无服务采样">
                <el-table-column prop="displayName" label="服务" min-width="180" show-overflow-tooltip />
                <el-table-column prop="serviceName" label="服务名" min-width="150" show-overflow-tooltip />
                <el-table-column label="状态" width="120">
                  <template #default="{ row }"><el-tag :type="row.status === 'Running' ? 'success' : 'danger'">{{ row.status }}</el-tag></template>
                </el-table-column>
              </el-table>
            </el-card>
          </div>
        </div>
      </el-tab-pane>

      <el-tab-pane name="errors">
        <template #label>
          <span class="ps-tab-label">错误中心 <el-tag size="small" round :type="errorCount ? 'warning' : 'success'" class="ps-tab-badge">{{ errorCount }}</el-tag></span>
        </template>
        <div class="ps-pane">
          <div class="ps-stat-grid is-compact">
            <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><Warning /></el-icon></div>
              <div><div class="ps-stat-value">{{ errors.summary?.iis4xx || 0 }}</div><div class="ps-stat-label">IIS 4xx（含 401）</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><CircleClose /></el-icon></div>
              <div><div class="ps-stat-value">{{ errors.summary?.iis5xx || 0 }}</div><div class="ps-stat-label">IIS 5xx</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><Document /></el-icon></div>
              <div><div class="ps-stat-value">{{ errors.summary?.ulsOccurrences || 0 }}</div><div class="ps-stat-label" title="默认不含 Monitorable 运行信息，可在下方筛选后展开">ULS 告警次数</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><Bell /></el-icon></div>
              <div><div class="ps-stat-value">{{ errors.summary?.eventLogCount || 0 }}</div><div class="ps-stat-label">EventLog</div></div></div>
          </div>
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-select v-model="errorMinutes" style="width:130px" @change="searchErrors">
                <el-option :value="1440" label="近 24 小时" /><el-option :value="4320" label="近 3 天" />
                <el-option :value="10080" label="近 7 天" /><el-option :value="43200" label="近 30 天" />
              </el-select>
              <el-select v-model="source" style="width:130px">
                <el-option value="all" label="全部来源" /><el-option value="iis" label="IIS" />
                <el-option value="uls" label="ULS" /><el-option value="eventlog" label="EventLog" />
              </el-select>
              <el-checkbox v-if="source === 'all' || source === 'uls'" v-model="includeMonitorable" @change="searchErrors">包含 Monitorable 运行信息</el-checkbox>
              <el-input v-model="keyword" clearable class="ps-search" placeholder="URL / 用户 / 消息" @keyup.enter="searchErrors" @clear="searchErrors" />
              <div class="ps-toolbar-right"><el-button type="primary" @click="searchErrors">查询</el-button></div>
            </div>
            <el-table :data="errors.items" size="small" empty-text="当前时间窗没有告警记录（不含 ULS Monitorable）">
              <el-table-column label="时间" width="120">
                <template #default="{ row }">
                  <el-tooltip :content="fmtTime(row.time)" placement="top"><span>{{ fmtShort(row.time) }}</span></el-tooltip>
                </template>
              </el-table-column>
              <el-table-column prop="source" width="96">
                <template #header><MetricHelp label="来源" help="IIS 是 HTTP 访问日志；ULS 是 SharePoint 统一日志；EventLog 是 Windows 事件日志。" /></template>
              </el-table-column>
              <el-table-column label="级别" width="96"><template #default="{ row }"><el-tag :type="severityType(row.severity)">{{ severityLabel(row.severity) }}</el-tag></template></el-table-column>
              <el-table-column prop="serverName" label="服务器" width="130" show-overflow-tooltip />
              <el-table-column prop="title" min-width="200" show-overflow-tooltip>
                <template #header><MetricHelp label="标题 / 分类" help="IIS 显示 HTTP 状态码和请求方法；ULS 显示“产品 / 类别”；EventLog 显示“日志 / 提供程序 / 事件 ID”。" /></template>
              </el-table-column>
              <el-table-column prop="username" label="用户" width="120" show-overflow-tooltip />
              <el-table-column prop="detail" min-width="260" show-overflow-tooltip>
                <template #header><MetricHelp label="URL / 消息" help="IIS 显示请求路径；ULS/EventLog 显示原始错误消息，悬停可查看更完整内容。" /></template>
              </el-table-column>
              <el-table-column prop="correlationId" label="Correlation ID" width="150" show-overflow-tooltip />
              <el-table-column width="78">
                <template #header><MetricHelp label="次数" help="相同 ULS/EventLog 记录在采集窗口内聚合后的出现次数；IIS 单条请求通常为 1。" /></template>
                <template #default="{ row }">{{ fmtInt(row.occurrenceCount) }}</template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, prev, pager, next" :total="errors.total || 0" :page-size="pageSize" :current-page="page" @current-change="changePage" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
