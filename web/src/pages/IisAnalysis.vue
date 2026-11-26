<script setup lang="ts">
import { ref, computed, nextTick, onMounted, onUnmounted, shallowRef, watch } from 'vue'
import * as echarts from 'echarts'
import { fetchTopUrls, fetchSlowRequests, fetchIisTrafficTrend } from '@/api/monitoring'
import { useAutoRefresh } from '@/composables/useAutoRefresh'
import PageShell from '@/components/PageShell.vue'
import MetricHelp from '@/components/MetricHelp.vue'
import { fmtDateTime } from '@/utils/time'

const items = ref<any[]>([])
const slow = ref<any[]>([])
const trend = ref<any>({ summary: {}, items: [] })
const slowTotal = ref(0)
const minMs = ref(2000)
const page = ref(1)
const pageSize = ref(50)
const loading = ref(false)
const withinMinutes = ref(1440) // 时间窗：默认近 24 小时
const requestScope = ref<'business' | 'all' | 'unassigned'>('business')
const windowLabel = { 360: '近 6 小时', 1440: '近 24 小时', 4320: '近 3 天', 10080: '近 7 天' } as Record<number, string>
const scopeOptions = [
  { value: 'business', label: '仅业务站点（推荐）' },
  { value: 'all', label: '全部请求（含中心内部）' },
  { value: 'unassigned', label: '仅未归属请求' }
]

// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('trend')
const trendChartRef = ref<HTMLDivElement>()
const trendChart = shallowRef<echarts.ECharts>()
const topKeyword = ref('')
const topRows = computed(() => {
  const k = topKeyword.value.trim().toLowerCase()
  if (!k) return items.value
  return items.value.filter((r: any) => `${siteLabel(r)} ${r.requestType}`.toLowerCase().includes(k))
})
const slowKeyword = ref('')
const slowRows = computed(() => {
  const k = slowKeyword.value.trim().toLowerCase()
  if (!k) return slow.value
  return slow.value.filter((r: any) => `${siteLabel(r)} ${r.username} ${r.clientIp} ${r.uriStem} ${r.requestType}`.toLowerCase().includes(k))
})
const worstP95 = computed(() => Math.max(0, ...items.value.map((r: any) => Number(r.p95Ms || 0))))
const worstP95Text = computed(() => formatDuration(worstP95.value))
const scopeLabel = computed(() => scopeOptions.find(x => x.value === requestScope.value)?.label ?? '全部请求')
const topEmptyText = computed(() => requestScope.value === 'business'
  ? '当前时间窗没有已归属到 SharePoint 站点的业务请求；可切换为“全部请求”查看中心内部或未映射流量'
  : '当前筛选范围暂无请求')
const slowEmptyText = computed(() => requestScope.value === 'business'
  ? '当前时间窗没有已归属业务站点的慢请求；可切换为“全部请求”查看中心内部或未映射流量'
  : `当前筛选范围暂无达到慢阈值（${minMs.value} ms）的请求`)

async function load() {
  loading.value = true
  try {
    const [top, sr, traffic] = await Promise.all([
      fetchTopUrls({ top: 20, withinMinutes: withinMinutes.value, requestScope: requestScope.value }),
      fetchSlowRequests({
        minMs: minMs.value, page: page.value, pageSize: pageSize.value,
        withinMinutes: withinMinutes.value, requestScope: requestScope.value
      }).catch(() => ({ items: [], total: 0 })),
      fetchIisTrafficTrend({ withinMinutes: withinMinutes.value, requestScope: requestScope.value })
        .catch(() => ({ summary: {}, items: [] })),
    ])
    items.value = top.items
    slow.value = sr.items || []
    slowTotal.value = sr.total || 0
    trend.value = traffic
    await nextTick()
    if (tab.value === 'trend') renderTrendChart()
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
const { intervalSeconds } = useAutoRefresh(load, 0)
const fmtTime = fmtDateTime
function onPage(p: number) { page.value = p; load() }
function onSize(s: number) { pageSize.value = s; page.value = 1; load() }
function searchWindow() { page.value = 1; load() }
function formatDuration(value: unknown) {
  const ms = Math.max(0, Number(value || 0))
  if (ms >= 1000) return `${(ms / 1000).toFixed(ms >= 10000 ? 1 : 2)} s`
  return `${Math.round(ms)} ms`
}
function averageRps(row: any) {
  return (Number(row.requestCount || 0) / 300).toFixed(2)
}
function errorRate(row: any) {
  const total = Number(row.requestCount || 0)
  if (!total) return '0%'
  return `${((Number(row.error5xxCount || 0) / total) * 100).toFixed(1)}%`
}
function siteLabel(row: any) {
  if (row.siteUrl) return row.siteUrl
  if (row.siteCollectionId) return `已映射站点 #${row.siteCollectionId}`
  return '未归属站点（中心内部 / 尚未映射）'
}
function requestTypeLabel(value: unknown) {
  const type = String(value || 'Other')
  return type === 'Other' ? '中心 API / 未分类' : type === 'Static' ? '静态资源' : type
}
function statusTagType(code: number) {
  if (code >= 500) return 'danger'
  if (code >= 400) return 'warning'
  if (code >= 200 && code < 300) return 'success'
  return 'info'
}
function fmtTrendTime(value: any) {
  return fmtTime(value).replace(/^20\d{2}\//, '')
}
function renderTrendChart() {
  if (!trendChartRef.value) return
  trendChart.value ??= echarts.init(trendChartRef.value)
  const values = Array.isArray(trend.value?.items) ? trend.value.items : []
  trendChart.value.setOption({
    tooltip: { trigger: 'axis' },
    legend: { top: 4, data: ['总请求', '动态请求', '活跃用户（代理并发）', 'IIS 连接峰值'] },
    grid: { left: 62, right: 65, top: 48, bottom: values.length > 300 ? 72 : 42 },
    dataZoom: values.length > 300
      ? [{ type: 'inside', start: 85, end: 100 }, { type: 'slider', height: 18, bottom: 12, start: 85, end: 100 }]
      : [],
    xAxis: {
      type: 'category',
      data: values.map((x: any) => fmtTrendTime(x.bucketStart)),
      axisLabel: { hideOverlap: true }
    },
    yAxis: [
      { type: 'value', name: '请求数 / 5分钟' },
      { type: 'value', name: '用户 / 连接', minInterval: 1 }
    ],
    series: [
      {
        name: '总请求', type: 'bar', barMaxWidth: 24,
        data: values.map((x: any) => Number(x.requestCount || 0)),
        itemStyle: { color: '#5b7cfa' }
      },
      {
        name: '动态请求', type: 'bar', barMaxWidth: 24,
        data: values.map((x: any) => x.dynamicRequestCount == null ? null : Number(x.dynamicRequestCount)),
        itemStyle: { color: '#67c23a' }
      },
      {
        name: '活跃用户（代理并发）', type: 'line', yAxisIndex: 1, showSymbol: false, smooth: true,
        data: values.map((x: any) => x.activeUsers == null ? null : Number(x.activeUsers)),
        lineStyle: { width: 2, color: '#e6a23c' }, itemStyle: { color: '#e6a23c' }
      },
      {
        name: 'IIS 连接峰值', type: 'line', yAxisIndex: 1, showSymbol: false, smooth: true,
        data: values.map((x: any) => x.peakIisConnections == null ? null : Number(x.peakIisConnections)),
        lineStyle: { width: 2, color: '#f56c6c' }, itemStyle: { color: '#f56c6c' }
      }
    ]
  }, true)
  trendChart.value.resize()
}
watch(tab, async value => {
  if (value !== 'trend') return
  await nextTick()
  renderTrendChart()
})
onMounted(load)
onUnmounted(() => trendChart.value?.dispose())
</script>

<template>
  <PageShell title="IIS / API 分析" icon="DataAnalysis"
    sub="查看访问量、动态请求、活跃用户/IIS 连接趋势，以及按 5 分钟窗口聚合的慢请求和错误压力。">
    <template #actions>
      <span style="color:#909399;font-size:13px">请求范围</span>
      <el-select v-model="requestScope" size="small" style="width:190px" @change="searchWindow">
        <el-option v-for="option in scopeOptions" :key="option.value" :value="option.value" :label="option.label" />
      </el-select>
      <span style="color:#909399;font-size:13px">时间窗</span>
      <el-select v-model="withinMinutes" size="small" style="width:130px" @change="searchWindow">
        <el-option :value="360" label="近 6 小时" />
        <el-option :value="1440" label="近 24 小时" />
        <el-option :value="4320" label="近 3 天" />
        <el-option :value="10080" label="近 7 天" />
      </el-select>
      <span style="color:#909399;font-size:13px">自动刷新</span>
      <el-select v-model="intervalSeconds" size="small" style="width:110px">
        <el-option :value="0" label="关闭" />
        <el-option :value="30" label="30 秒" />
        <el-option :value="60" label="60 秒" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-alert
      v-if="requestScope === 'business'"
      type="info"
      :closable="false"
      show-icon
      title="默认只统计已归属到 SharePoint 站点的业务请求；中心自身 API、Agent 心跳和尚未映射的站点流量已隐藏。"
    />
    <el-alert
      v-else-if="requestScope === 'unassigned'"
      type="warning"
      :closable="false"
      show-icon
      title="当前仅显示未归属流量。这类流量通常是监控中心自身 API，也可能是站点映射缺失，不能直接当作 DMS 业务访问量。"
    />

    <el-tabs v-model="tab" class="ps-tabs" v-loading="loading">
      <el-tab-pane name="trend">
        <template #label><span class="ps-tab-label">访问与并发趋势</span></template>
        <div class="ps-pane">
          <div class="ps-stat-grid is-compact">
            <div class="ps-stat-card">
              <div class="ps-stat-icon blue"><el-icon><Histogram /></el-icon></div>
              <div>
                <div class="ps-stat-value">{{ Number(trend.summary?.totalRequests || 0).toLocaleString() }}</div>
                <div class="ps-stat-label"><MetricHelp label="时间窗总访问量" help="当前请求范围内全部 IIS 请求数；默认不包含中心自身 API 和未映射站点。" /></div>
                <div class="metric-sub">5xx {{ Number(trend.summary?.total5xx || 0).toLocaleString() }}（{{ trend.summary?.error5xxRate || 0 }}%）</div>
              </div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon indigo"><el-icon><DataLine /></el-icon></div>
              <div>
                <div class="ps-stat-value">{{ Number(trend.summary?.peakRps || 0).toFixed(2) }}</div>
                <div class="ps-stat-label"><MetricHelp label="峰值 RPS" help="单个 5 分钟窗口的请求数 ÷ 300 秒。它不是秒级采样得到的瞬时 RPS。" /></div>
              </div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon orange"><el-icon><User /></el-icon></div>
              <div>
                <div class="ps-stat-value">{{ Number(trend.summary?.peakActiveUsers || 0).toLocaleString() }}</div>
                <div class="ps-stat-label"><MetricHelp label="峰值活跃用户（代理并发）" help="5 分钟窗口内去重的已登录业务用户数。匿名用户不计入，不能等同于秒级同时在线人数。" /></div>
              </div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon red"><el-icon><Connection /></el-icon></div>
              <div>
                <div class="ps-stat-value">{{ Number(trend.summary?.peakIisConnections || 0).toLocaleString() }}</div>
                <div class="ps-stat-label"><MetricHelp label="IIS 连接峰值" help="服务器性能采样中最高的 IIS 当前连接数，反映服务器连接压力；不是用户并发数。" /></div>
              </div>
            </div>
          </div>
          <el-alert type="info" :closable="false" show-icon
            title="并发口径：活跃用户是 5 分钟去重代理并发；IIS 连接数是服务器连接峰值。两者不能相加，也不能替代真实并发压测。" />
          <el-card class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">访问量与并发趋势</span>
                <span class="ps-card-sub">{{ scopeLabel }} · 5 分钟桶 · {{ windowLabel[withinMinutes] || ('近 ' + withinMinutes + ' 分钟') }}</span>
              </div>
            </template>
            <div ref="trendChartRef" v-show="trend.items?.length" style="height:420px;width:100%"></div>
            <el-empty v-if="!trend.items?.length" description="当前请求范围没有可绘制的访问趋势；未归属流量可切换到“全部请求”查看" />
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="top">
        <template #label>
          <span class="ps-tab-label">Top 慢请求
            <el-tag size="small" round :type="worstP95 > 3000 ? 'danger' : 'info'" class="ps-tab-badge">P95 峰值 {{ worstP95Text }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="topKeyword" clearable class="ps-search" placeholder="搜索站点地址 / 请求类型" />
              <div class="ps-toolbar-right">
                <el-tag size="small" type="info" effect="plain">{{ scopeLabel }}</el-tag>
                <span class="ps-card-sub">{{ windowLabel[withinMinutes] || ('近 ' + withinMinutes + ' 分钟') }}</span>
              </div>
            </div>
            <el-table :data="topRows" size="small" :empty-text="topEmptyText">
              <el-table-column min-width="260" show-overflow-tooltip>
                <template #header><MetricHelp label="站点" help="请求所属 SharePoint 网站集。中心自身 API 或尚未完成站点映射的请求没有站点归属。" /></template>
                <template #default="{ row }">
                  <span :class="{ 'unassigned-site': !row.siteCollectionId }">{{ siteLabel(row) }}</span>
                </template>
              </el-table-column>
              <el-table-column prop="requestType" width="150">
                <template #header><MetricHelp label="请求类别" help="由请求分类器识别的页面、下载、上传、搜索等类型；Other 通常是中心自身 API 或尚未映射的请求。" /></template>
                <template #default="{ row }">{{ requestTypeLabel(row.requestType) }}</template>
              </el-table-column>
              <el-table-column prop="requestCount" width="115" sortable>
                <template #header><MetricHelp label="请求数" help="这个 5 分钟统计窗口内的请求总数。下方小字是按 300 秒折算的该窗口平均 RPS。" /></template>
                <template #default="{ row }">
                  <div>{{ Number(row.requestCount || 0).toLocaleString() }}</div>
                  <div class="metric-sub">{{ averageRps(row) }} RPS 均值</div>
                </template>
              </el-table-column>
              <el-table-column prop="error5xxCount" width="95" sortable>
                <template #header><MetricHelp label="5xx 错误" help="HTTP 500-599 的请求数，包含本系统 API 的 500 错误。它不等于 SharePoint 用户看到错误的人数。" /></template>
                <template #default="{ row }">
                  <span :class="{ 'danger-count': Number(row.error5xxCount) > 0 }">{{ Number(row.error5xxCount || 0).toLocaleString() }}</span>
                </template>
              </el-table-column>
              <el-table-column width="100">
                <template #header><MetricHelp label="5xx 占比" help="本窗口内 5xx 错误数 ÷ 总请求数。容量验收绿区要求 5xx < 0.5%。" /></template>
                <template #default="{ row }">{{ errorRate(row) }}</template>
              </el-table-column>
              <el-table-column prop="p95Ms" width="115" sortable>
                <template #header><MetricHelp label="P95 延迟" help="95% 的请求不慢于该值，单位是毫秒。例如 120130 ms 等于约 120.13 秒。" /></template>
                <template #default="{ row }">
                  <el-tooltip :content="`${Number(row.p95Ms || 0).toLocaleString()} ms`" placement="top">
                    <span>{{ formatDuration(row.p95Ms) }}</span>
                  </el-tooltip>
                </template>
              </el-table-column>
              <el-table-column prop="p99Ms" width="115" sortable>
                <template #header><MetricHelp label="P99 延迟" help="99% 的请求不慢于该值，用来观察最慢的 1% 请求；单位是毫秒。" /></template>
                <template #default="{ row }">
                  <el-tooltip :content="`${Number(row.p99Ms || 0).toLocaleString()} ms`" placement="top">
                    <span>{{ formatDuration(row.p99Ms) }}</span>
                  </el-tooltip>
                </template>
              </el-table-column>
              <el-table-column width="180">
                <template #header><MetricHelp label="统计时段" help="这一行汇总的 5 分钟窗口起始时间。Top 表按 P95 延迟从高到低排列，不代表请求量排行。" /></template>
                <template #default="{ row }">{{ fmtTime(row.bucketStart) }}</template>
              </el-table-column>
            </el-table>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="slow">
        <template #label>
          <span class="ps-tab-label">慢请求明细
            <el-tag v-if="slowTotal" size="small" round type="warning" class="ps-tab-badge">{{ slowTotal }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <MetricHelp label="慢阈值" help="只列出耗时大于等于该值的单条请求。默认 2000 ms，适合定位严重慢请求。" />
              <el-input-number v-model="minMs" :min="0" :step="500" size="small" style="width:140px" @change="searchWindow" />
              <el-input v-model="slowKeyword" clearable class="ps-search" placeholder="搜索用户 / IP / URL / 类型（当前页）" />
              <div class="ps-toolbar-right">
                <el-tag size="small" type="info" effect="plain">{{ scopeLabel }}</el-tag>
                <span class="ps-card-sub">{{ windowLabel[withinMinutes] || ('近 ' + withinMinutes + ' 分钟') }}</span>
              </div>
            </div>
            <el-table :data="slowRows" size="small" :empty-text="slowEmptyText">
              <el-table-column width="170">
                <template #header><MetricHelp label="请求时间" help="这条单条请求在 IIS 中记录的起始时间。" /></template>
                <template #default="{ row }">{{ fmtTime(row.requestTime) }}</template>
              </el-table-column>
              <el-table-column prop="timeTakenMs" width="110" sortable>
                <template #header><MetricHelp label="耗时" help="IIS time-taken，即服务端处理这条请求的耗时。" /></template>
                <template #default="{ row }">{{ formatDuration(row.timeTakenMs) }}</template>
              </el-table-column>
              <el-table-column prop="username" width="160" show-overflow-tooltip>
                <template #header><MetricHelp label="用户" help="IIS 日志中的 cs-username。匿名、Windows 认证握手或未开启用户名记录时可能为空。" /></template>
                <template #default="{ row }">{{ row.username || '匿名' }}</template>
              </el-table-column>
              <el-table-column prop="clientIp" width="140">
                <template #header><MetricHelp label="客户端 IP" help="发起请求的客户端地址，用于定位具体机器。" /></template>
              </el-table-column>
              <el-table-column prop="csMethod" width="80">
                <template #header><MetricHelp label="方法" help="HTTP 方法，例如 GET、POST、OPTIONS。" /></template>
              </el-table-column>
              <el-table-column min-width="280" show-overflow-tooltip>
                <template #header><MetricHelp label="请求 URL" help="IIS 记录的原始路径和查询参数，可直接定位慢接口或慢文档。" /></template>
                <template #default="{ row }">{{ row.uriStem }}{{ row.uriQuery ? '?' + row.uriQuery : '' }}</template>
              </el-table-column>
              <el-table-column prop="statusCode" width="90">
                <template #header><MetricHelp label="HTTP 状态" help="200 表示成功；4xx 通常是认证、权限或资源问题；5xx 表示服务器端错误。" /></template>
                <template #default="{ row }">
                  <el-tag size="small" :type="statusTagType(Number(row.statusCode))">{{ row.statusCode }}</el-tag>
                </template>
              </el-table-column>
              <el-table-column prop="requestType" width="150">
                <template #header><MetricHelp label="请求类别" help="请求分类器识别的类型；Other 一般是中心 API 或尚未映射的请求。" /></template>
                <template #default="{ row }">{{ requestTypeLabel(row.requestType) }}</template>
              </el-table-column>
              <el-table-column min-width="180" show-overflow-tooltip>
                <template #header><MetricHelp label="站点" help="请求映射到的 SharePoint 网站集；未归属表示中心内部 API 或站点映射尚未完成。" /></template>
                <template #default="{ row }">
                  <span :class="{ 'unassigned-site': !row.siteCollectionId }">{{ siteLabel(row) }}</span>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next, jumper"
                :total="slowTotal" :page-size="pageSize" :current-page="page" :page-sizes="[20, 50, 100, 200]"
                @current-change="onPage" @size-change="onSize" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>

<style scoped>
.unassigned-site {
  color: #a8abb2;
}

.danger-count {
  color: #f56c6c;
  font-weight: 600;
}
</style>

