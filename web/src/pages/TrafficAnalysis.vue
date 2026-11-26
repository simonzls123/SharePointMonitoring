<script setup lang="ts">
import { onMounted, onUnmounted, ref, computed, shallowRef, watch, nextTick } from 'vue'
import * as echarts from 'echarts'
import { fetchTrafficOverview, fetchTopUsers, fetchToolActivity } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { parseUtc, fmtDateTime } from '@/utils/time'

const withinMinutes = ref(4320)
const sort = ref('requests')
const suspiciousOnly = ref(false)
const loading = ref(false)
const overview = ref<any>({ timeline: [], byClient: [] })
const users = ref<any[]>([])
const tools = ref<any[]>([])
const trafficChartRef = ref<HTMLDivElement>()
const clientChartRef = ref<HTMLDivElement>()
const trafficChart = shallowRef<echarts.ECharts>()
const clientChart = shallowRef<echarts.ECharts>()

// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('overview')
const userKeyword = ref(''); const userPage = ref(1); const userPageSize = ref(20)
const toolKeyword = ref(''); const toolPage = ref(1); const toolPageSize = ref(20)
const filteredUsers = computed(() => {
  const k = userKeyword.value.trim().toLowerCase()
  if (!k) return users.value
  return users.value.filter((u: any) => String(u.username ?? '').toLowerCase().includes(k))
})
const pagedUsers = computed(() => filteredUsers.value.slice((userPage.value - 1) * userPageSize.value, userPage.value * userPageSize.value))
const filteredTools = computed(() => {
  const k = toolKeyword.value.trim().toLowerCase()
  if (!k) return tools.value
  return tools.value.filter((t: any) =>
    `${t.username} ${t.clientFamily} ${t.siteUrl} ${t.riskLevel}`.toLowerCase().includes(k))
})
const pagedTools = computed(() => filteredTools.value.slice((toolPage.value - 1) * toolPageSize.value, toolPage.value * toolPageSize.value))
const riskyToolCount = computed(() => tools.value.filter((t: any) => t.riskLevel === 'Red').length)

async function load() {
  loading.value = true
  try {
    const params = { withinMinutes: withinMinutes.value }
    const [traffic, top, tool] = await Promise.all([
      fetchTrafficOverview(params),
      fetchTopUsers({ ...params, top: 50, sort: sort.value }),
      fetchToolActivity({ ...params, top: 100, suspiciousOnly: suspiciousOnly.value })
    ])
    overview.value = traffic
    users.value = top.items || []
    tools.value = tool.items || []
    await nextTick()
    renderCharts()
  } finally { loading.value = false }
}

function renderCharts() {
  if (trafficChartRef.value) {
    trafficChart.value ??= echarts.init(trafficChartRef.value)
    const rows = overview.value.timeline || []
    trafficChart.value.setOption({
      tooltip: { trigger: 'axis' }, legend: { data: ['总访问', '失败', 'WebDAV'] },
      grid: { left: 55, right: 20, top: 45, bottom: 55 },
      xAxis: { type: 'category', data: rows.map((x: any) => fmtShortTime(x.bucketStart)), axisLabel: { rotate: 35 } },
      yAxis: { type: 'value' },
      series: [
        { name: '总访问', type: 'line', smooth: true, showSymbol: false, data: rows.map((x: any) => x.requests) },
        { name: '失败', type: 'line', smooth: true, showSymbol: false, data: rows.map((x: any) => x.failures), itemStyle: { color: '#f56c6c' } },
        { name: 'WebDAV', type: 'line', smooth: true, showSymbol: false, data: rows.map((x: any) => x.webDavOperations), itemStyle: { color: '#e6a23c' } }
      ]
    })
  }
  if (clientChartRef.value) {
    clientChart.value ??= echarts.init(clientChartRef.value)
    clientChart.value.setOption({
      // 图例在左、饼在右；饼上不画引导线标签（客户端名很长，画了会互相压字，实测）
      tooltip: { trigger: 'item', formatter: '{b}: {c} 次 ({d}%)' },
      legend: { orient: 'vertical', left: 0, top: 'middle', itemWidth: 10, itemHeight: 10, textStyle: { fontSize: 12 } },
      series: [{
        type: 'pie', radius: ['44%', '66%'], center: ['68%', '52%'],
        label: { show: false }, labelLine: { show: false },
        emphasis: { label: { show: true, fontSize: 13, fontWeight: 'bold', formatter: '{b}\n{c}' } },
        data: (overview.value.byClient || []).map((x: any) => ({ name: clientName(x.clientFamily), value: x.requests }))
      }]
    })
  }
}

function fmtInt(v?: number) { return Number(v || 0).toLocaleString() }
function fmtBytes(v?: number) {
  const n = Number(v || 0)
  if (n >= 1024 ** 3) return `${(n / 1024 ** 3).toFixed(1)} GB`
  if (n >= 1024 ** 2) return `${(n / 1024 ** 2).toFixed(1)} MB`
  if (n >= 1024) return `${(n / 1024).toFixed(1)} KB`
  return `${n} B`
}
const fmtTime = fmtDateTime
function fmtShortTime(v?: string) {
  const d = parseUtc(v)
  if (!d) return ''
  return withinMinutes.value > 1440 ? `${d.getMonth() + 1}-${d.getDate()} ${d.getHours()}:00` : `${d.getHours().toString().padStart(2, '0')}:${d.getMinutes().toString().padStart(2, '0')}`
}
const clientLabels: Record<string, string> = {
  Browser: '浏览器', WindowsWebDav: 'Windows 资源管理器', WebDav: 'WebDAV', MicrosoftOffice: 'Office',
  OneDrive: 'OneDrive', PowerShell: 'PowerShell', PnPPowerShell: 'PnP PowerShell', CSOM: 'CSOM',
  ScriptClient: '脚本客户端', Unknown: '未知客户端'
}
function clientName(v?: string) { return clientLabels[v || ''] || v || '未知' }
function riskType(v?: string) { return v === 'Red' ? 'danger' : v === 'Yellow' ? 'warning' : 'success' }

watch([withinMinutes, sort, suspiciousOnly], load)
onMounted(load)
onUnmounted(() => { trafficChart.value?.dispose(); clientChart.value?.dispose() })
</script>

<template>
  <PageShell title="访问与工具行为" icon="Aim"
    sub="统计口径：只要 IIS 有记录就计入总访问与用户排行；401/404/500 等失败也统计。用户排行与工具活动各自可搜索、可翻页">
    <template #actions>
      <el-select v-model="withinMinutes" size="small" style="width:130px">
        <el-option :value="60" label="近 1 小时" />
        <el-option :value="1440" label="近 24 小时" />
        <el-option :value="4320" label="近 3 天" />
        <el-option :value="10080" label="近 7 天" />
        <el-option :value="43200" label="近 30 天" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs" v-loading="loading">
      <el-tab-pane name="overview">
        <template #label><span class="ps-tab-label">概览</span></template>
        <div class="ps-pane">
          <div class="ps-stat-grid">
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><View /></el-icon></div>
              <div><div class="ps-stat-value">{{ fmtInt(overview.totalRequests) }}</div><div class="ps-stat-label">总访问量</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><User /></el-icon></div>
              <div><div class="ps-stat-value">{{ fmtInt(overview.distinctUsers) }}</div><div class="ps-stat-label">已识别用户</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon green"><el-icon><CircleCheck /></el-icon></div>
              <div><div class="ps-stat-value">{{ overview.successRate || 0 }}<small> %</small></div><div class="ps-stat-label">成功率</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><Warning /></el-icon></div>
              <div><div class="ps-stat-value">{{ fmtInt(overview.failureRequests) }}<small> · WebDAV {{ fmtInt(overview.webDavOperations) }}</small></div><div class="ps-stat-label">失败请求 / WebDAV 操作</div></div></div>
          </div>
          <el-row :gutter="12">
            <el-col :span="16">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">访问趋势</span></template>
                <div ref="trafficChartRef" style="height:300px" />
              </el-card>
            </el-col>
            <el-col :span="8">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">客户端来源</span></template>
                <div ref="clientChartRef" style="height:300px" />
              </el-card>
            </el-col>
          </el-row>
          <div class="ps-chip-row">
            <div class="ps-chip" @click="tab = 'users'">最近谁访问最多 <b>{{ filteredUsers.length }}</b></div>
            <div class="ps-chip" @click="tab = 'tools'">工具活动 <b>{{ filteredTools.length }}</b></div>
            <div class="ps-chip static">下行流量 <b>{{ fmtBytes(overview.bytesSent) }}</b></div>
          </div>
        </div>
      </el-tab-pane>

      <el-tab-pane name="users">
        <template #label>
          <span class="ps-tab-label">用户排行 <el-tag size="small" round class="ps-tab-badge">{{ filteredUsers.length }}</el-tag></span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="userKeyword" clearable class="ps-search" placeholder="搜索用户名" @input="userPage = 1" />
              <el-select v-model="sort" size="small" style="width:150px">
                <el-option value="requests" label="按访问次数" /><el-option value="bytes" label="按下行流量" />
                <el-option value="failures" label="按失败次数" /><el-option value="writes" label="按写操作" />
              </el-select>
            </div>
            <el-table :data="pagedUsers" size="small" empty-text="暂无 IIS 用户聚合数据">
              <el-table-column type="index" label="#" width="50" />
              <el-table-column prop="username" label="用户" min-width="180" show-overflow-tooltip />
              <el-table-column label="访问" width="105"><template #default="{ row }">{{ fmtInt(row.requestCount) }}</template></el-table-column>
              <el-table-column label="失败" width="105"><template #default="{ row }"><span :style="{color:row.failureCount?'#f56c6c':''}">{{ fmtInt(row.failureCount) }}</span></template></el-table-column>
              <el-table-column label="失败率" width="90"><template #default="{ row }">{{ row.failureRate }}%</template></el-table-column>
              <el-table-column label="WebDAV" width="105"><template #default="{ row }">{{ fmtInt(row.webDavOperationCount) }}</template></el-table-column>
              <el-table-column label="写操作" width="100"><template #default="{ row }">{{ fmtInt(row.writeOperationCount) }}</template></el-table-column>
              <el-table-column label="下行流量" width="110"><template #default="{ row }">{{ fmtBytes(row.bytesSent) }}</template></el-table-column>
              <el-table-column label="客户端" min-width="200">
                <template #default="{ row }"><el-tag v-for="c in row.clientFamilies" :key="c" size="small" style="margin:2px">{{ clientName(c) }}</el-tag></template>
              </el-table-column>
              <el-table-column label="最后访问" width="170"><template #default="{ row }">{{ fmtTime(row.lastSeenUtc) }}</template></el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredUsers.length"
                v-model:current-page="userPage" v-model:page-size="userPageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="tools">
        <template #label>
          <span class="ps-tab-label">工具行为
            <el-tag v-if="riskyToolCount > 0" size="small" round type="danger" class="ps-tab-badge">{{ riskyToolCount }} 高风险</el-tag>
            <el-tag v-else size="small" round class="ps-tab-badge">{{ filteredTools.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="toolKeyword" clearable class="ps-search" placeholder="搜索用户 / 客户端 / Site / 风险" @input="toolPage = 1" />
              <div class="ps-toolbar-right"><el-checkbox v-model="suspiciousOnly">只看疑似批量行为</el-checkbox></div>
            </div>
            <el-table :data="pagedTools" size="small" empty-text="当前时间窗没有工具活动">
              <el-table-column label="风险" width="80"><template #default="{ row }"><el-tag :type="riskType(row.riskLevel)">{{ row.riskLevel }}</el-tag></template></el-table-column>
              <el-table-column prop="username" label="用户" min-width="140" show-overflow-tooltip />
              <el-table-column label="客户端" width="140" show-overflow-tooltip><template #default="{ row }">{{ clientName(row.clientFamily) }}</template></el-table-column>
              <el-table-column label="Site" min-width="180" show-overflow-tooltip><template #default="{ row }">{{ row.siteUrl || '未归属站点' }}</template></el-table-column>
              <el-table-column label="10 分钟峰值" width="115"><template #default="{ row }">{{ fmtInt(row.maxRequests10m) }}</template></el-table-column>
              <el-table-column label="WebDAV 峰值" width="115"><template #default="{ row }">{{ fmtInt(row.maxWebDav10m) }}</template></el-table-column>
              <el-table-column label="写入峰值" width="100"><template #default="{ row }">{{ fmtInt(row.maxWrites10m) }}</template></el-table-column>
              <el-table-column label="总下行" width="100"><template #default="{ row }">{{ fmtBytes(row.bytesSent) }}</template></el-table-column>
              <el-table-column label="判定原因" min-width="180" show-overflow-tooltip><template #default="{ row }">{{ row.reasons?.join('；') || '未越过批量阈值' }}</template></el-table-column>
              <el-table-column label="最后活动" width="130">
                <template #default="{ row }">
                  <el-tooltip :content="fmtTime(row.lastSeenUtc)" placement="top"><span>{{ fmtShortTime(row.lastSeenUtc) }}</span></el-tooltip>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredTools.length"
                v-model:current-page="toolPage" v-model:page-size="toolPageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
