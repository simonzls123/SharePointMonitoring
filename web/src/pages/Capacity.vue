<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, shallowRef, watch } from 'vue'
import * as echarts from 'echarts'
import {
  createCapacityChange, fetchCapacityChanges, fetchCapacityDataHealth, fetchCapacityDrilldown,
  fetchCapacityEstimate, fetchCapacityHourly, fetchChangeImpact, fetchLoadTests,
  fetchProcessForensics, fetchProcessForensicsDetail,
  fetchSharePointHealthDetails, fetchSharePointHealthHourly, fetchSqlPerfHourly,
  fetchServerPerfHourly, fetchVolumeDetails,
  importCapacityChanges
} from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import MetricHelp from '@/components/MetricHelp.vue'
import { fmtDateTime } from '@/utils/time'
import { ElMessage } from 'element-plus'

const withinHours = ref(24)
const serverIds = ref<number[]>([])
const serverOptions = ref<any[]>([])
const currentUsers = ref(20000)
const userBasis = ref<'registered' | 'dau' | 'peak_concurrent'>('registered')
const loading = ref(false)
const rows = ref<any[]>([])
const perfRows = ref<any[]>([])
const sqlPerfRows = ref<any[]>([])
const dataHealth = ref<any>(null)
const sharePointHealth = ref<any[]>([])
const loadTests = ref<any[]>([])
const estimateRows = ref<any[]>([])
const changeImpact = ref<any>(null)
const changes = ref<any[]>([])
const volumeDetails = ref<any>({ wfe: [], sql: [] })
const processForensics = ref<any[]>([])
const processDetail = ref<any>(null)
const processVisible = ref(false)
const drill = ref<any>(null)
const drillVisible = ref(false)
const healthDetail = ref<any>(null)
const healthVisible = ref(false)
const changeVisible = ref(false)
const changeForm = ref({
  occurredUtc: new Date().toISOString(), changeType: 'Config', title: '',
  description: '', owner: '', affectedServers: ''
})
const chartRef = ref<HTMLDivElement>()
const chart = shallowRef<echarts.ECharts>()

const latestRows = computed(() => {
  const latest = rows.value.length ? rows.value.reduce((a, b) => {
    const at = new Date(a.bucketStart).getTime()
    const bt = new Date(b.bucketStart).getTime()
    return bt >= at ? b : a
  }).bucketStart : null
  return latest ? rows.value.filter(x => x.bucketStart === latest) : []
})
const timeline = computed(() => aggregateTimeline(rows.value))
const peakUsers = computed(() => Math.max(0, ...timeline.value.map(x => Number(x.peakUsers || 0))))
const peakRps = computed(() => Math.max(0, ...timeline.value.map(x => Number(x.peakRps || 0))))
const totalRequests = computed(() => latestRows.value.reduce((s, x) => s + Number(x.requestCount || 0), 0))
const latestP95 = computed(() => Math.max(0, ...latestRows.value.map(x => Number(x.p95Ms || 0))))
const latestBucket = computed(() => latestRows.value[0]?.bucketStart ? fmtDateTime(latestRows.value[0].bucketStart) : '暂无小时数据')
const estimateNote = computed(() => estimateRows.value[0]?.note ?? '当前只有筛查值，仍需负载测试确认')
const healthType = computed(() => dataHealth.value?.status === 'HEALTHY' ? 'success'
  : dataHealth.value?.status === 'IDLE' ? 'info' : 'warning')
const healthTitle = computed(() => {
  if (!dataHealth.value) return '采集健康：加载中'
  if (dataHealth.value.status === 'IDLE')
    return `采集健康：空闲（${dataHealth.value.statusReason ?? '无新增业务请求'}）`
  const stale = (dataHealth.value.sources ?? []).filter((x: any) => ['STALE', 'UNKNOWN'].includes(x.status)).length
  const nodes = (dataHealth.value.nodes ?? []).filter((x: any) => x.degradation).length
  return `采集健康：${dataHealth.value.status === 'HEALTHY' ? '正常' : '降级'}；异常节点 ${nodes}，非新鲜数据源 ${stale}`
})
const volumeRows = computed(() => {
  const rows: any[] = []
  for (const sample of volumeDetails.value?.wfe ?? []) {
    const volumes = Array.isArray(sample.volumes) ? sample.volumes : []
    for (const v of volumes) {
      rows.push({
        layer: 'WFE', serverId: sample.serverId, collectTime: sample.collectTime,
        name: v.Name ?? v.name, freePercent: v.FreePercent ?? v.freePercent,
        freeMb: v.FreeMb ?? v.freeMb
      })
    }
  }
  for (const sample of volumeDetails.value?.sql ?? []) {
    const volumes = Array.isArray(sample.volumes) ? sample.volumes : []
    for (const v of volumes) {
      const total = Number(v.total_bytes ?? 0)
      const available = Number(v.available_bytes ?? 0)
      rows.push({
        layer: 'SQL', serverId: sample.sqlServerId, collectTime: sample.collectTime,
        name: v.volume_mount_point ?? v.volumeMountPoint,
        freePercent: total > 0 ? (available * 100 / total).toFixed(2) : null,
        freeMb: Math.round(available / 1024 / 1024)
      })
    }
  }
  return rows.slice(0, 100)
})
const processEvidence = computed(() => {
  try {
    const value = JSON.parse(processDetail.value?.processesJson || '[]')
    return Array.isArray(value) ? value : []
  } catch { return [] }
})

function fmtNumber(value: any, suffix = '') {
  return value === null || value === undefined || value === ''
    ? '—'
    : `${Number(value).toLocaleString()}${suffix}`
}

function fmtMb(value: any) {
  return value === null || value === undefined ? '—' : `${(Number(value) / 1024 / 1024).toFixed(1)} MB`
}

function statusText(value: string | undefined) {
  return ({ UNKNOWN: '不可判定', SCREENING_ONLY: '筛查通过', AT_RISK: '余量不足' } as Record<string, string>)[value ?? ''] ?? '不可判定'
}

function aggregateTimeline(items: any[]) {
  const map = new Map<string, any>()
  for (const row of items) {
    const key = row.bucketStart
    const bucket = map.get(key) ?? { bucketStart: key, users: 0, peakUsers: 0, requests: 0, peakRps: 0, p95: 0 }
    bucket.users += Number(row.activeUserCount || 0)
    bucket.peakUsers += Number(row.peakActiveUsers5m || 0)
    bucket.requests += Number(row.requestCount || 0)
    bucket.peakRps += Number(row.peakRps || 0)
    bucket.p95 = Math.max(bucket.p95, Number(row.p95Ms || 0))
    map.set(key, bucket)
  }
  return [...map.values()].sort((a, b) => a.bucketStart.localeCompare(b.bucketStart))
}

function renderChart() {
  if (!chartRef.value) return
  chart.value ??= echarts.init(chartRef.value)
  const values = aggregateTimeline(rows.value)
  const changeMarks = values.length === 0 ? [] : (changeImpact.value?.changes ?? [])
    .map((c: any) => {
      const at = new Date(c.occurredUtc).getTime()
      const nearest = values.reduce((best: any, current: any) =>
        Math.abs(new Date(current.bucketStart).getTime() - at) < Math.abs(new Date(best.bucketStart).getTime() - at)
          ? current : best, values[0])
      return { name: c.title, xAxis: fmtDateTime(nearest.bucketStart) }
    })
    .slice(0, 30)
  chart.value.setOption({
    tooltip: { trigger: 'axis' },
    legend: { data: ['活跃用户', '动态 RPS', 'P95 ms'] },
    grid: { left: 55, right: 55, top: 45, bottom: 45 },
    xAxis: { type: 'category', data: values.map(x => fmtDateTime(x.bucketStart)) },
    yAxis: [{ type: 'value', name: '用户 / RPS' }, { type: 'value', name: 'P95 ms' }],
    series: [
      {
        name: '活跃用户', type: 'line', showSymbol: false, data: values.map(x => x.users),
        markLine: { symbol: 'none', lineStyle: { color: '#e6a23c', type: 'dashed' }, label: { show: false }, data: changeMarks }
      },
      { name: '动态 RPS', type: 'line', showSymbol: false, data: values.map(x => x.peakRps) },
      { name: 'P95 ms', type: 'line', yAxisIndex: 1, showSymbol: false, data: values.map(x => x.p95) }
    ]
  })
}

async function load() {
  loading.value = true
  try {
    const estimateHours = 720
    const [capacity, perf, sqlPerf, spHealth, tests, health, e2000, e5000, impact, changeData, volumes, processData] = await Promise.all([
      fetchCapacityHourly({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchServerPerfHourly({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchSqlPerfHourly({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchSharePointHealthHourly({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchLoadTests(),
      fetchCapacityDataHealth({ serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchCapacityEstimate({
        currentUsers: currentUsers.value,
        additionalUsers: 2000,
        targetMode: 'additional',
        userBasis: userBasis.value,
        withinHours: estimateHours,
        serverIds: serverIds.value.length ? serverIds.value : undefined
      }),
      fetchCapacityEstimate({
        currentUsers: currentUsers.value,
        additionalUsers: 5000,
        targetMode: 'additional',
        userBasis: userBasis.value,
        withinHours: estimateHours,
        serverIds: serverIds.value.length ? serverIds.value : undefined
      }),
      fetchChangeImpact({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchCapacityChanges({ withinDays: Math.max(30, Math.ceil(withinHours.value / 24)), take: 200 }),
      fetchVolumeDetails({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined }),
      fetchProcessForensics({ withinHours: withinHours.value, serverIds: serverIds.value.length ? serverIds.value : undefined })
    ])
    rows.value = capacity.items ?? []
    perfRows.value = perf.items ?? []
    sqlPerfRows.value = sqlPerf.items ?? []
    sharePointHealth.value = spHealth.items ?? []
    loadTests.value = tests.items ?? []
    dataHealth.value = health
    if (!serverOptions.value.length && health.nodes?.length) serverOptions.value = health.nodes
    estimateRows.value = [e2000, e5000]
    changeImpact.value = impact
    changes.value = changeData.items ?? []
    volumeDetails.value = volumes
    processForensics.value = processData.items ?? []
    await nextTick()
    renderChart()
  } finally { loading.value = false }
}

async function openDrill(row?: any) {
  const bucket = row?.observedBucket || latestRows.value[0]?.bucketStart
  if (!bucket) {
    ElMessage.warning('当前没有可下钻的小时桶')
    return
  }
  drill.value = await fetchCapacityDrilldown({
    bucketStart: bucket,
    serverIds: serverIds.value.length ? serverIds.value : undefined
  })
  drillVisible.value = true
}

async function saveChange() {
  if (!changeForm.value.title.trim()) {
    ElMessage.warning('请填写变更标题')
    return
  }
  await createCapacityChange({ ...changeForm.value, occurredUtc: new Date(changeForm.value.occurredUtc).toISOString() })
  ElMessage.success('变更已登记')
  changeVisible.value = false
  await load()
}

async function openHealth(row: any) {
  healthDetail.value = await fetchSharePointHealthDetails({
    bucketStart: row.bucketStart,
    serverId: row.serverId
  })
  healthVisible.value = true
}

async function openProcess(row: any) {
  processDetail.value = await fetchProcessForensicsDetail(row.id)
  processVisible.value = true
}

async function onCsvChange(uploadFile: any) {
  const text = await uploadFile.raw?.text?.()
  if (!text) return
  const result = await importCapacityChanges(text)
  ElMessage[result.failed ? 'warning' : 'success'](`导入 ${result.imported} 条，失败 ${result.failed} 条`)
  await load()
}

watch([withinHours, serverIds, currentUsers, userBasis], load)
onMounted(load)
onUnmounted(() => chart.value?.dispose())
</script>

<template>
  <PageShell title="容量驾驶舱" icon="TrendCharts"
    sub="小时级用户、动态 RPS、延迟和 WFE 资源趋势；数据由 Worker 从真实监控表聚合">
    <template #actions>
      <el-select v-model="withinHours" size="small" style="width:130px">
        <el-option :value="24" label="近 24 小时" />
        <el-option :value="168" label="近 7 天" />
        <el-option :value="720" label="近 30 天" />
        <el-option :value="2160" label="近 90 天" />
      </el-select>
      <el-select v-model="serverIds" multiple collapse-tags clearable filterable
        placeholder="全部节点" size="small" style="width:260px">
        <el-option v-for="node in serverOptions" :key="node.id"
          :label="`${node.serverName} (${node.serverRole})`" :value="node.id" />
      </el-select>
      <span class="ps-card-sub">当前用户</span>
      <el-input-number v-model="currentUsers" :min="1" :step="1000" size="small" style="width:130px" />
      <el-select v-model="userBasis" size="small" style="width:150px">
        <el-option value="registered" label="注册用户口径" />
        <el-option value="dau" label="日活用户口径" />
        <el-option value="peak_concurrent" label="峰值并发口径" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <div v-loading="loading">
      <div class="ps-stat-grid">
        <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><User /></el-icon></div><div><div class="ps-stat-value">{{ peakUsers }}</div><div class="ps-stat-label"><MetricHelp label="峰值 5 分钟用户" help="在一个 5 分钟窗口内产生有效业务请求的去重用户数。它是并发代理值，不等于注册用户数或日活用户数。" /></div></div></div>
        <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><DataLine /></el-icon></div><div><div class="ps-stat-value">{{ peakRps.toFixed(1) }}</div><div class="ps-stat-label"><MetricHelp label="峰值动态 RPS" help="峰值 5 分钟窗口内的业务请求数除以 300 秒。静态资源、401 认证握手、健康探针和监控自身流量不应计入。" /></div></div></div>
        <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><Histogram /></el-icon></div><div><div class="ps-stat-value">{{ totalRequests.toLocaleString() }}</div><div class="ps-stat-label"><MetricHelp label="最新小时请求" help="最新一个完整小时桶内的全部 IIS 请求数，包含成功和失败请求。" /></div></div></div>
        <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><Timer /></el-icon></div><div><div class="ps-stat-value">{{ latestP95 }}<small> ms</small></div><div class="ps-stat-label"><MetricHelp label="最新小时 P95" help="最新小时中 95% 请求未超过的延迟。容量绿区要求业务 P95 小于 2000 ms。" /></div></div></div>
      </div>
      <el-alert :title="healthTitle" :type="healthType" :closable="false" show-icon style="margin-bottom:16px" />
      <el-alert v-if="peakUsers < 20" type="warning" :closable="false" show-icon style="margin-bottom:16px"
        title="当前峰值活跃用户样本少于 20 人，不能据此判断新增 2,000 / 5,000 用户后的承载能力；请先确认已采集到真实 DMS 用户与站点流量。" />

      <el-card class="ps-card">
        <template #header><div class="ps-card-head"><span class="ps-card-title">容量趋势</span><span class="ps-card-sub">{{ latestBucket }} · 小时桶</span></div></template>
        <div ref="chartRef" style="height:360px"></div>
        <el-empty v-if="!loading && !rows.length" description="等待 Worker 生成小时容量数据；当前不会显示伪造的 0" />
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">容量筛查（当前 {{ fmtNumber(currentUsers) }} 人 + 新增目标）</span><span class="ps-card-sub">2000 / 5000 是新增人数，不是目标总数；仅筛查，不是承载承诺</span></div></template>
        <el-table :data="estimateRows" size="small" empty-text="暂无筛查数据">
          <el-table-column width="90"><template #header><MetricHelp label="新增目标" help="在“当前用户”基础上新增的人数；默认新增目标为 2,000 和 5,000，不是目标总数。" /></template><template #default="{ row }">{{ fmtNumber(row.additionalUsers) }}</template></el-table-column>
          <el-table-column width="105"><template #header><MetricHelp label="目标总用户" help="当前用户口径人数加上新增目标后的总人数。" /></template><template #default="{ row }">{{ fmtNumber(row.targetTotalUsers) }}</template></el-table-column>
          <el-table-column width="110"><template #header><MetricHelp label="目标峰值并发" help="由当前峰值并发比例换算出的目标口径并发用户数；不是把注册用户直接当作并发。" /></template><template #default="{ row }">{{ fmtNumber(row.targetConcurrentUsers) }}</template></el-table-column>
          <el-table-column width="110"><template #header><MetricHelp label="目标动态 RPS" help="按当前每用户请求速率、目标并发人数和场景放大系数估算的目标业务请求速率。" /></template><template #default="{ row }">{{ fmtNumber(row.targetRps) }}</template></el-table-column>
          <el-table-column width="100"><template #header><MetricHelp label="筛查余量" help="资源安全上限与当前压力比较后的初步余量。筛查值只能用于判断瓶颈方向，不能替代 60 分钟压测。" /></template><template #default="{ row }">{{ fmtNumber(row.additionalUserHeadroom, ' 人') }}</template></el-table-column>
          <el-table-column width="90"><template #header><MetricHelp label="限制层" help="最先接近安全阈值的资源层，例如 WFE CPU、SQL CPU、磁盘、网络或内容库。" /></template><template #default="{ row }">{{ row.limitingLayer || '—' }}</template></el-table-column>
          <el-table-column width="95"><template #header><MetricHelp label="耗尽估算" help="按当前增长趋势预计距离阈值的天数。样本不足、增长不稳定或数据不完整时显示“不可算”。" /></template><template #default="{ row }">{{ row.growth?.daysToLimit ? `${row.growth.daysToLimit} 天` : '不可算' }}</template></el-table-column>
          <el-table-column width="80"><template #header><MetricHelp label="置信度" help="由历史覆盖、真实用户样本、平台健康、数据新鲜度和压测完成情况共同决定。没有目标和 soak 压测时不能为 High。" /></template><template #default="{ row }">{{ row.confidence || 'Low' }}</template></el-table-column>
          <el-table-column width="90"><template #header><MetricHelp label="状态" help="Green 表示满足全部容量门槛；Yellow/红色表示压力越线；不可判定表示输入数据不足，不能等同于系统正常。" /></template><template #default="{ row }">{{ statusText(row.status) }}</template></el-table-column>
          <el-table-column label="证据" width="90"><template #default="{ row }"><el-button link size="small" @click="openDrill(row)">下钻</el-button></template></el-table-column>
        </el-table>
        <div class="capacity-reasons">
          <div v-for="row in estimateRows" :key="row.additionalUsers" class="capacity-reason">
            <strong>新增 {{ fmtNumber(row.additionalUsers) }} 人：</strong>{{ row.reason || row.note || estimateNote }}
          </div>
        </div>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header>
          <div class="ps-card-head">
            <span class="ps-card-title">变更关联与容量异常</span>
            <span class="ps-card-sub">{{ changeImpact?.method || '按时间接近关联，不能直接认定因果' }}</span>
          </div>
        </template>
        <div class="ps-toolbar">
          <el-button size="small" type="primary" @click="changeVisible = true">登记变更</el-button>
          <el-upload :auto-upload="false" :show-file-list="false" accept=".csv,text/csv" :on-change="onCsvChange">
            <el-button size="small">CSV 导入</el-button>
          </el-upload>
          <span class="ps-card-sub">CSV 列：occurredUtc,changeType,title,description,owner,externalId,affectedServers</span>
        </div>
        <el-alert v-if="changeImpact && !changeImpact.hasEnoughData" type="info" :closable="false"
          :title="changeImpact.reason" style="margin-bottom:12px" />
        <el-table v-else :data="changeImpact?.anomalies ?? []" size="small" empty-text="当前窗口未识别到异常峰值">
          <el-table-column label="小时" width="165"><template #default="{ row }">{{ fmtDateTime(row.bucketStart) }}</template></el-table-column>
          <el-table-column prop="peakUsers" label="峰值用户" width="95" />
          <el-table-column prop="peakRps" label="峰值 RPS" width="95" />
          <el-table-column prop="p95Ms" label="P95 ms" width="90" />
          <el-table-column prop="rpsDeltaPercent" label="RPS 较前 6 桶 %" width="135" />
          <el-table-column label="最近变更" min-width="230" show-overflow-tooltip>
            <template #default="{ row }">{{ row.nearestChange ? `${row.nearestChange.title}（${row.minutesFromChange} 分钟）` : '—' }}</template>
          </el-table-column>
          <el-table-column prop="association" label="判定边界" min-width="250" show-overflow-tooltip />
        </el-table>
        <el-divider content-position="left">已登记变更（{{ changes.length }}）</el-divider>
        <el-table :data="changes" size="small" max-height="260" empty-text="暂无变更登记">
          <el-table-column label="UTC" width="165"><template #default="{ row }">{{ fmtDateTime(row.occurredUtc) }}</template></el-table-column>
          <el-table-column prop="changeType" label="类型" width="110" />
          <el-table-column prop="title" label="标题" min-width="220" show-overflow-tooltip />
          <el-table-column prop="owner" label="负责人" width="120" />
          <el-table-column prop="affectedServers" label="服务器" min-width="180" show-overflow-tooltip />
          <el-table-column prop="source" label="来源" width="90" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">逐卷磁盘空间</span><span class="ps-card-sub">WFE 逻辑卷和 SQL 数据/日志卷；未知卷不补 0</span></div></template>
        <el-table :data="volumeRows" size="small" max-height="280" empty-text="尚未采集到逐卷明细">
          <el-table-column prop="layer" label="层" width="75" />
          <el-table-column prop="serverId" label="节点 ID" width="90" />
          <el-table-column prop="name" label="卷" min-width="130" />
          <el-table-column label="剩余 %" width="100"><template #default="{ row }">{{ row.freePercent == null ? '—' : `${row.freePercent}%` }}</template></el-table-column>
          <el-table-column label="可用" width="120"><template #default="{ row }">{{ row.freeMb == null ? '—' : `${Number(row.freeMb).toLocaleString()} MB` }}</template></el-table-column>
          <el-table-column label="采样时间" width="170"><template #default="{ row }">{{ fmtDateTime(row.collectTime) }}</template></el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">进程异常现场</span><span class="ps-card-sub">主机 CPU≥85% 或单进程 CPU≥60% 时自动保存 Top 10 进程；保留 PID、路径、命令行、父进程和当时资源</span></div></template>
        <el-table :data="processForensics" size="small" max-height="360" empty-text="当前窗口没有进程异常快照">
          <el-table-column label="时间" width="165"><template #default="{ row }">{{ fmtDateTime(row.collectTime) }}</template></el-table-column>
          <el-table-column prop="serverName" label="服务器" min-width="140" />
          <el-table-column label="主机 CPU" width="100"><template #default="{ row }">{{ row.hostCpuPercent == null ? '—' : `${row.hostCpuPercent}%` }}</template></el-table-column>
          <el-table-column label="主进程" min-width="190"><template #default="{ row }">{{ row.primaryProcessName || '—' }}（{{ row.primaryProcessId ?? '?' }}）</template></el-table-column>
          <el-table-column label="进程 CPU" width="100"><template #default="{ row }">{{ row.primaryCpuPercent == null ? '—' : `${row.primaryCpuPercent}%` }}</template></el-table-column>
          <el-table-column prop="triggerReason" label="触发原因" min-width="260" show-overflow-tooltip />
          <el-table-column prop="dumpStatus" label="Dump" width="110" />
          <el-table-column label="操作" width="80"><template #default="{ row }"><el-button link size="small" @click="openProcess(row)">现场</el-button></template></el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">最新容量明细</span><span class="ps-card-sub">按服务器展示，避免把多台 WFE 的峰值相加成“精确总并发”</span></div></template>
        <el-table :data="latestRows" size="small" empty-text="暂无小时容量数据">
          <el-table-column prop="serverName" label="服务器" min-width="160" />
          <el-table-column prop="activeUserCount" label="小时活跃用户" width="120" />
          <el-table-column prop="peakActiveUsers5m" label="峰值 5 分钟用户" width="140" />
          <el-table-column prop="dynamicRequestCount" label="动态请求" width="110" />
          <el-table-column prop="peakRps" label="峰值 RPS" width="100" />
          <el-table-column prop="p95Ms" label="P95 ms" width="100" />
          <el-table-column prop="p99Ms" label="P99 ms" width="100" />
          <el-table-column prop="error5xxCount" label="5xx" width="80" />
          <el-table-column prop="status503Count" label="503" width="80" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">请求体验与大文件分布</span><span class="ps-card-sub">P50/P75/P95/P99、慢请求阈值和文件大小分档</span></div></template>
        <el-table :data="latestRows" size="small" empty-text="暂无请求质量数据">
          <el-table-column prop="serverName" label="服务器" min-width="145" />
          <el-table-column prop="p50Ms" label="P50 ms" width="85" />
          <el-table-column prop="p75Ms" label="P75 ms" width="85" />
          <el-table-column prop="p95Ms" label="P95 ms" width="85" />
          <el-table-column prop="p99Ms" label="P99 ms" width="85" />
          <el-table-column prop="slow1sCount" label=">1s" width="75" />
          <el-table-column prop="slow3sCount" label=">3s" width="75" />
          <el-table-column prop="slow5sCount" label=">5s" width="75" />
          <el-table-column prop="fileSizeSmallCount" label="<1MB" width="80" />
          <el-table-column prop="fileSize1To10MbCount" label="1-10MB" width="85" />
          <el-table-column prop="fileSize10To100MbCount" label="10-100MB" width="100" />
          <el-table-column prop="fileSizeOver100MbCount" label=">100MB" width="85" />
          <el-table-column prop="auth401Count" label="401" width="75" />
          <el-table-column prop="staticRequestCount" label="静态" width="75" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">小时 WFE 资源</span><span class="ps-card-sub">CPU、队列、内存、磁盘和 ASP.NET 排队</span></div></template>
        <el-table :data="perfRows.slice(-20).reverse()" size="small" empty-text="暂无性能小时数据">
          <el-table-column prop="serverName" label="服务器" min-width="150" />
          <el-table-column prop="cpuAvg" label="CPU 平均" width="100" />
          <el-table-column prop="cpuP95" label="CPU P95" width="100" />
          <el-table-column prop="cpuMax" label="CPU 最大" width="100" />
          <el-table-column prop="memoryAvailableAvgPercent" label="可用内存 %" width="120" />
          <el-table-column prop="diskFreeMinPercent" label="磁盘最小剩余 %" width="140" />
          <el-table-column prop="aspnetRequestsQueuedP95" label="队列 P95" width="100" />
          <el-table-column prop="aspnetRequestWaitMsP95" label="等待 P95 ms" width="120" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">WFE 磁盘 / 网络 / 请求压力</span><span class="ps-card-sub">磁盘延迟、IOPS、NIC、IIS 请求吞吐、拒绝和 GC</span></div></template>
        <el-table :data="perfRows.slice(-20).reverse()" size="small" empty-text="暂无高级 WFE 指标">
          <el-table-column prop="serverName" label="服务器" min-width="145" />
          <el-table-column prop="diskReadLatencyMsP95" label="磁盘读 P95 ms" width="125" />
          <el-table-column prop="diskWriteLatencyMsP95" label="磁盘写 P95 ms" width="125" />
          <el-table-column prop="diskReadIopsAvg" label="读 IOPS" width="95" />
          <el-table-column prop="diskWriteIopsAvg" label="写 IOPS" width="95" />
          <el-table-column prop="nicUtilizationPercentP95" label="NIC P95 %" width="100" />
          <el-table-column prop="aspnetRequestsPerSecAvg" label="IIS RPS" width="90" />
          <el-table-column prop="aspnetRequestsExecutingP95" label="执行中 P95" width="105" />
          <el-table-column prop="aspnetRequestsRejectedTotal" label="拒绝累计" width="95" />
          <el-table-column prop="gcTimePercentP95" label="GC P95 %" width="95" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">w3wp 工作进程峰值</span><span class="ps-card-sub">按服务器取小时 P95/最大值；原始明细保留 app pool 与 PID</span></div></template>
        <el-table :data="perfRows.slice(-20).reverse()" size="small" empty-text="暂无 w3wp 进程指标">
          <el-table-column prop="serverName" label="服务器" min-width="180" />
          <el-table-column prop="w3wpCpuPercentP95" label="CPU P95 %" width="110" />
          <el-table-column label="私有内存最大" width="140"><template #default="{ row }">{{ fmtMb(row.w3wpPrivateBytesMax) }}</template></el-table-column>
          <el-table-column prop="w3wpThreadsMax" label="线程最大" width="105" />
          <el-table-column prop="aspnetRequestsQueuedP95" label="ASP 排队 P95" width="120" />
          <el-table-column prop="aspnetRequestWaitMsP95" label="等待 P95 ms" width="120" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">SQL 实例压力</span><span class="ps-card-sub">CPU、Batch Requests、缓存命中率、PLE、连接和锁等待</span></div></template>
        <el-table :data="sqlPerfRows.slice(-20).reverse()" size="small" empty-text="暂无 SQL 性能小时数据">
          <el-table-column prop="sqlServerId" label="SQL 节点" width="100" />
          <el-table-column prop="cpuP95" label="CPU P95 %" width="105" />
          <el-table-column prop="batchRequestsAvg" label="Batch/s 平均" width="120" />
          <el-table-column prop="batchRequestsP95" label="Batch/s P95" width="115" />
          <el-table-column prop="bufferCacheHitRatioAvg" label="缓存命中 %" width="120" />
          <el-table-column prop="pageLifeExpectancyMinSec" label="PLE 最小秒" width="115" />
          <el-table-column prop="userConnectionsPeak" label="连接峰值" width="100" />
          <el-table-column prop="lockWaitsP95" label="锁等待 P95" width="110" />
          <el-table-column prop="latchWaitsP95" label="Latch P95" width="105" />
          <el-table-column prop="hostCpuP95" label="主机 CPU P95" width="115" />
          <el-table-column prop="availablePhysicalMemoryAvgPercent" label="主机可用内存 %" width="140" />
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">SharePoint 平台健康</span><span class="ps-card-sub">Health Analyzer / Timer Job / Search / Cache / ULS / 应用池</span></div></template>
        <el-table :data="sharePointHealth.slice(-20).reverse()" size="small" empty-text="暂无 SharePoint 健康小时数据">
          <el-table-column prop="bucketStart" label="小时" min-width="160" />
          <el-table-column prop="serverName" label="服务器" min-width="140" />
          <el-table-column label="状态" width="100"><template #default="{ row }"><el-tag size="small" :type="row.status === 'HEALTHY' ? 'success' : row.status === 'DEGRADED' ? 'danger' : 'info'">{{ row.status }}</el-tag></template></el-table-column>
          <el-table-column prop="healthAnalyzerCriticalCount" label="HA 严重" width="90" />
          <el-table-column prop="timerJobFailureCount" label="Timer 失败" width="100" />
          <el-table-column prop="searchErrorCount" label="Search 错误" width="105" />
          <el-table-column prop="searchCrawlStatus" label="爬网状态" width="105" />
          <el-table-column prop="searchCrawlDurationMinutes" label="爬网分钟" width="95" />
          <el-table-column prop="ulsUnexpectedCount" label="ULS 异常" width="100" />
          <el-table-column prop="appPoolUnplannedRecycleCount" label="应用池回收" width="110" />
          <el-table-column label="服务" width="140"><template #default="{ row }">{{ row.wfeServiceHealthy === false || row.searchServiceHealthy === false || row.distributedCacheHealthy === false || row.officeOnlineHealthy === false ? '异常' : row.wfeServiceHealthy === true ? '正常' : '未知' }}</template></el-table-column>
          <el-table-column prop="reason" label="原因" min-width="260" show-overflow-tooltip />
          <el-table-column label="明细" width="80"><template #default="{ row }"><el-button link size="small" @click="openHealth(row)">查看</el-button></template></el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><div class="ps-card-head"><span class="ps-card-title">压测档案</span><span class="ps-card-sub">只展示真实执行记录；未执行的目标不会生成通过结论</span></div></template>
        <el-table :data="loadTests" size="small" empty-text="暂无压测档案">
          <el-table-column prop="id" label="ID" width="70" />
          <el-table-column prop="name" label="场景" min-width="180" />
          <el-table-column prop="targetUrl" label="目标" min-width="220" show-overflow-tooltip />
          <el-table-column prop="targetConcurrentUsers" label="目标并发" width="100" />
          <el-table-column prop="status" label="状态" width="100" />
          <el-table-column prop="startedUtc" label="开始" min-width="160" />
          <el-table-column prop="finishedUtc" label="结束" min-width="160" />
        </el-table>
      </el-card>
    </div>

    <el-drawer v-model="drillVisible" title="容量瓶颈证据链" size="78%">
      <template v-if="drill">
        <el-alert :type="drill.hasData ? 'info' : 'warning'" :closable="false" show-icon
          :title="`UTC ${fmtDateTime(drill.bucketStart)} 至 ${fmtDateTime(drill.bucketEnd)}；${drill.hasData ? '可从下列证据定位限制层' : '本小时没有可用证据，先看数据质量'}`" />
        <el-descriptions :column="2" border size="small" style="margin-top:14px">
          <el-descriptions-item label="容量节点">{{ drill.capacity.length }}</el-descriptions-item>
          <el-descriptions-item label="WFE 资源">{{ drill.serverPerf.length }}</el-descriptions-item>
          <el-descriptions-item label="SQL 资源">{{ drill.sqlPerf.length }}</el-descriptions-item>
          <el-descriptions-item label="平台健康">{{ drill.platformHealth.length }}</el-descriptions-item>
        </el-descriptions>
        <h4>慢请求分口径</h4>
        <el-table :data="drill.slowRequests" size="small" empty-text="无请求质量证据">
          <el-table-column prop="serverName" label="服务器" min-width="140" />
          <el-table-column prop="requestType" label="类型" width="110" />
          <el-table-column prop="p95Ms" label="P95 ms" width="90" />
          <el-table-column prop="p99Ms" label="P99 ms" width="90" />
          <el-table-column prop="slow3s" label=">3s" width="75" />
          <el-table-column prop="slow5s" label=">5s" width="75" />
        </el-table>
        <h4>WFE 资源</h4>
        <el-table :data="drill.serverPerf" size="small" empty-text="无 WFE 资源证据">
          <el-table-column prop="serverId" label="服务器" width="90" />
          <el-table-column prop="cpuP95" label="CPU P95" width="100" />
          <el-table-column prop="diskReadLatencyMsP95" label="磁盘读 P95" width="110" />
          <el-table-column prop="diskWriteLatencyMsP95" label="磁盘写 P95" width="110" />
          <el-table-column prop="nicUtilizationPercentP95" label="NIC P95" width="100" />
          <el-table-column prop="aspnetRequestsQueuedP95" label="队列 P95" width="100" />
        </el-table>
        <h4>SQL 资源</h4>
        <el-table :data="drill.sqlPerf" size="small" empty-text="无 SQL 证据">
          <el-table-column prop="sqlServerId" label="SQL 节点" width="100" />
          <el-table-column prop="cpuP95" label="SQL CPU P95" width="110" />
          <el-table-column prop="hostCpuP95" label="主机 CPU P95" width="110" />
          <el-table-column prop="pageLifeExpectancyMinSec" label="PLE 最小" width="100" />
          <el-table-column prop="lockWaitsP95" label="锁等待 P95" width="110" />
        </el-table>
        <h4>平台健康</h4>
        <el-table :data="drill.platformHealth" size="small" empty-text="无平台健康证据">
          <el-table-column prop="status" label="状态" width="100" />
          <el-table-column prop="reason" label="原因" min-width="320" show-overflow-tooltip />
        </el-table>
        <h4>ULS / EventLog 错误</h4>
        <el-table :data="[...(drill.uls ?? []), ...(drill.eventLog ?? [])]" size="small" max-height="260" empty-text="本小时无错误样本">
          <el-table-column label="时间" width="165"><template #default="{ row }">{{ fmtDateTime(row.timestamp || row.timeCreated) }}</template></el-table-column>
          <el-table-column prop="level" label="级别" width="90" />
          <el-table-column prop="message" label="消息" min-width="420" show-overflow-tooltip />
        </el-table>
      </template>
    </el-drawer>

    <el-dialog v-model="changeVisible" title="登记发布/配置变更" width="620px">
      <el-form label-width="110px">
        <el-form-item label="发生时间"><el-date-picker v-model="changeForm.occurredUtc" type="datetime" style="width:100%" /></el-form-item>
        <el-form-item label="类型"><el-select v-model="changeForm.changeType" style="width:100%">
          <el-option value="Release" label="发布" /><el-option value="Config" label="配置" />
          <el-option value="Patch" label="补丁" /><el-option value="Backup" label="备份" />
          <el-option value="Infrastructure" label="基础设施" /><el-option value="Other" label="其他" />
        </el-select></el-form-item>
        <el-form-item label="标题"><el-input v-model="changeForm.title" maxlength="200" /></el-form-item>
        <el-form-item label="说明"><el-input v-model="changeForm.description" type="textarea" :rows="3" /></el-form-item>
        <el-form-item label="负责人"><el-input v-model="changeForm.owner" /></el-form-item>
        <el-form-item label="服务器"><el-input v-model="changeForm.affectedServers" placeholder="逗号分隔" /></el-form-item>
      </el-form>
      <template #footer><el-button @click="changeVisible = false">取消</el-button><el-button type="primary" @click="saveChange">保存</el-button></template>
    </el-dialog>

    <el-drawer v-model="healthVisible" title="SharePoint 平台健康报告" size="72%">
      <template v-if="healthDetail?.snapshot">
        <el-descriptions :column="3" border size="small">
          <el-descriptions-item label="采集时间">{{ fmtDateTime(healthDetail.snapshot.collectedAtUtc) }}</el-descriptions-item>
          <el-descriptions-item label="机器">{{ healthDetail.snapshot.machineName }}</el-descriptions-item>
          <el-descriptions-item label="Search">{{ healthDetail.snapshot.searchServiceStatus || '未知' }}</el-descriptions-item>
          <el-descriptions-item label="爬网状态">{{ healthDetail.snapshot.searchCrawlStatus || '未知' }}</el-descriptions-item>
          <el-descriptions-item label="爬网耗时">{{ healthDetail.snapshot.searchCrawlDurationMinutes == null ? '未知' : `${healthDetail.snapshot.searchCrawlDurationMinutes} 分钟` }}</el-descriptions-item>
          <el-descriptions-item label="Office Online">{{ healthDetail.snapshot.officeOnlineStatus || '未知' }}</el-descriptions-item>
        </el-descriptions>
        <h4>Health Analyzer 报告（{{ healthDetail.findings.length }}）</h4>
        <el-table :data="healthDetail.findings" size="small" empty-text="该快照无逐条报告">
          <el-table-column prop="severity" label="级别" width="90" />
          <el-table-column prop="title" label="标题" min-width="220" />
          <el-table-column prop="category" label="分类" width="140" />
          <el-table-column prop="reportStatus" label="状态" width="100" />
          <el-table-column prop="explanation" label="说明" min-width="260" show-overflow-tooltip />
          <el-table-column prop="remedy" label="修复建议" min-width="260" show-overflow-tooltip />
        </el-table>
        <h4>服务应用状态（{{ healthDetail.services.length }}）</h4>
        <el-table :data="healthDetail.services" size="small" empty-text="该快照无服务应用明细">
          <el-table-column prop="serviceName" label="服务" min-width="220" />
          <el-table-column prop="serviceType" label="类型" min-width="260" show-overflow-tooltip />
          <el-table-column prop="status" label="状态" width="110" />
          <el-table-column label="健康" width="90"><template #default="{ row }">{{ row.healthy == null ? '未知' : row.healthy ? '是' : '否' }}</template></el-table-column>
        </el-table>
      </template>
      <el-empty v-else description="该小时没有 OM 平台健康快照" />
    </el-drawer>

    <el-drawer v-model="processVisible" title="进程异常现场" size="76%">
      <template v-if="processDetail">
        <el-descriptions :column="3" border size="small">
          <el-descriptions-item label="采集时间">{{ fmtDateTime(processDetail.collectTime) }}</el-descriptions-item>
          <el-descriptions-item label="主机 CPU">{{ processDetail.hostCpuPercent ?? '—' }}%</el-descriptions-item>
          <el-descriptions-item label="进程数">{{ processDetail.processCount }}</el-descriptions-item>
          <el-descriptions-item label="触发原因" :span="3">{{ processDetail.triggerReason }}</el-descriptions-item>
          <el-descriptions-item label="主进程">{{ processDetail.primaryProcessName || '—' }} / PID {{ processDetail.primaryProcessId ?? '—' }}</el-descriptions-item>
          <el-descriptions-item label="私有内存">{{ processDetail.primaryPrivateBytes == null ? '—' : `${(processDetail.primaryPrivateBytes / 1024 / 1024).toFixed(1)} MB` }}</el-descriptions-item>
          <el-descriptions-item label="父 PID">{{ processDetail.primaryParentProcessId ?? '—' }}</el-descriptions-item>
          <el-descriptions-item label="Dump">{{ processDetail.dumpStatus || '未生成' }}</el-descriptions-item>
          <el-descriptions-item label="Dump 大小">{{ processDetail.dumpBytes == null ? '—' : `${(processDetail.dumpBytes / 1024 / 1024).toFixed(1)} MB` }}</el-descriptions-item>
          <el-descriptions-item label="Dump 路径" :span="3"><code class="process-command">{{ processDetail.dumpPath || '—' }}</code></el-descriptions-item>
          <el-descriptions-item label="可执行路径" :span="2">{{ processDetail.primaryExecutablePath || '—' }}</el-descriptions-item>
          <el-descriptions-item label="启动时间">{{ fmtDateTime(processDetail.primaryStartUtc) }}</el-descriptions-item>
          <el-descriptions-item label="命令行" :span="3"><code class="process-command">{{ processDetail.primaryCommandLine || '—' }}</code></el-descriptions-item>
        </el-descriptions>
        <h4>Top 进程</h4>
        <el-table :data="processEvidence" size="small">
          <el-table-column prop="ProcessId" label="PID" width="80" />
          <el-table-column prop="ProcessName" label="进程" min-width="160" />
          <el-table-column label="CPU %" width="90"><template #default="{ row }">{{ row.CpuPercent ?? '—' }}</template></el-table-column>
          <el-table-column label="私有内存" width="120"><template #default="{ row }">{{ (row.PrivateBytes / 1024 / 1024).toFixed(1) }} MB</template></el-table-column>
          <el-table-column prop="ThreadCount" label="线程" width="80" />
          <el-table-column prop="HandleCount" label="句柄" width="80" />
          <el-table-column prop="CommandLine" label="命令行" min-width="320" show-overflow-tooltip />
        </el-table>
        <pre class="process-json">{{ JSON.stringify(processEvidence, null, 2) }}</pre>
      </template>
    </el-drawer>
  </PageShell>
</template>

<style scoped>
.capacity-reasons {
  margin-top: 12px;
  padding: 10px 12px;
  border-radius: 8px;
  background: var(--el-fill-color-lighter);
  color: var(--el-text-color-regular);
  line-height: 1.65;
}
.capacity-reason + .capacity-reason { margin-top: 6px; }
.process-command {
  display: block;
  white-space: pre-wrap;
  word-break: break-all;
}
.process-json {
  max-height: 280px;
  overflow: auto;
  padding: 12px;
  border-radius: 8px;
  background: var(--el-fill-color-lighter);
  font-size: 12px;
}
</style>
