<script setup lang="ts">
import { ref, computed, onMounted, shallowRef, watch, onUnmounted, nextTick } from 'vue'
import * as echarts from 'echarts'
import client from '@/api/client'
import { exportCapacityReport, fetchCapacityReport } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { ElMessage } from 'element-plus'

const tab = ref('daily')
const loading = ref(false)
const daily = ref<any>(null)
const weekly = ref<any>(null)
const monthly = ref<any>(null)
const split = ref<any>(null)
const capReport = ref<any>(null)
const capPeriod = ref<'month' | 'quarter'>('month')
const capCurrentUsers = ref(20000)
const capAdditionalUsers = ref(5000)

// —— 列表 UI 状态（2026-09-22：按 #/archive 的做法补查询 + 分页）
const siteKeyword = ref(''); const sitePage = ref(1); const sitePageSize = ref(20)
const dbKeyword = ref(''); const dbPage = ref(1); const dbPageSize = ref(20)
const splitKeyword = ref(''); const splitPage = ref(1); const splitPageSize = ref(20)

const siteRows = computed(() => {
  const k = siteKeyword.value.trim().toLowerCase()
  const all = daily.value?.siteScores ?? []
  return k ? all.filter((s: any) => `${s.url} ${s.recommendation}`.toLowerCase().includes(k)) : all
})
const pagedSiteRows = computed(() => siteRows.value.slice((sitePage.value - 1) * sitePageSize.value, sitePage.value * sitePageSize.value))
const dbRows = computed(() => {
  const k = dbKeyword.value.trim().toLowerCase()
  const all = daily.value?.contentDbs ?? []
  return k ? all.filter((d: any) => `${d.dbName} ${d.riskLevel}`.toLowerCase().includes(k)) : all
})
const pagedDbRows = computed(() => dbRows.value.slice((dbPage.value - 1) * dbPageSize.value, dbPage.value * dbPageSize.value))
const splitRows = computed(() => {
  const k = splitKeyword.value.trim().toLowerCase()
  const all = split.value?.sites ?? []
  return k ? all.filter((s: any) => `${s.url} ${s.recommendation}`.toLowerCase().includes(k)) : all
})
const pagedSplitRows = computed(() => splitRows.value.slice((splitPage.value - 1) * splitPageSize.value, splitPage.value * splitPageSize.value))

const dbList = computed<any[]>(() => daily.value?.contentDbs ?? [])
const redDbCount = computed(() => dbList.value.filter((d: any) => d.riskLevel === 'Red').length)
const growingDbCount = computed(() => dbList.value.filter((d: any) => Number(d.growth30Gb) > 0).length)
const totalDbGb = computed(() => Math.round(dbList.value.reduce((a: number, d: any) => a + Number(d.sizeGb || 0), 0)))
const todayCount = (level: string) =>
  (daily.value?.newAlerts ?? []).find((x: any) => x.level === level)?.count ?? 0

const weeklyChartRef = ref<HTMLDivElement>()
const monthlyChartRef = ref<HTMLDivElement>()
const splitPieRef = ref<HTMLDivElement>()
const weeklyChart = shallowRef<echarts.ECharts>()
const monthlyChart = shallowRef<echarts.ECharts>()
const splitPie = shallowRef<echarts.ECharts>()

/** 页签 → 需要的数据集（容量风险复用日报的 Content DB 快照） */
function datasetOf(name: string) {
  if (name === 'capacity') return 'daily'
  if (name === 'capreport') return 'capreport'
  return name
}

async function load(name: string) {
  loading.value = true
  try {
    if (name === 'daily') daily.value = (await client.get('/api/reports/daily')).data
    if (name === 'weekly') weekly.value = (await client.get('/api/reports/weekly')).data
    if (name === 'monthly') monthly.value = (await client.get('/api/reports/monthly')).data
    if (name === 'split') split.value = (await client.get('/api/reports/site-split')).data
    if (name === 'capreport') capReport.value = await fetchCapacityReport({
      period: capPeriod.value, currentUsers: capCurrentUsers.value,
      additionalUsers: capAdditionalUsers.value, targetMode: 'additional',
      userBasis: 'registered', safetyMargin: 1.2
    })
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}

function downloadBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url; a.download = fileName; document.body.appendChild(a); a.click(); a.remove()
  URL.revokeObjectURL(url)
}

async function exportCap(format: 'md' | 'pdf' | 'xlsx') {
  try {
    const res = await exportCapacityReport({
      period: capPeriod.value, currentUsers: capCurrentUsers.value,
      additionalUsers: capAdditionalUsers.value, targetMode: 'additional',
      userBasis: 'registered', safetyMargin: 1.2
    }, format)
    downloadBlob(res.data, `capacity-${capPeriod.value}.${format}`)
  } catch (e: any) {
    ElMessage.error(e.response?.data?.message || '导出失败')
  }
}

function handleTabClick(name: string) {
  tab.value = name
  load(datasetOf(name))
  // 页签切回来后容器尺寸才有效，重算一次，否则图表宽度可能是 0
  nextTick(() => { weeklyChart.value?.resize(); monthlyChart.value?.resize(); splitPie.value?.resize() })
}

watch(() => weekly.value, async () => {
  await nextTick()
  if (!weeklyChartRef.value || !weekly.value) return
  weeklyChart.value ??= echarts.init(weeklyChartRef.value)
  const trend = weekly.value.siteScoreTrend ?? []
  weeklyChart.value.setOption({
    // left:'center' 且不画 y 轴名：默认位置会和标题叠在一起（实测）
    title: { text: '近 7 天 Site 平均评分', left: 'center', textStyle: { fontSize: 14 } },
    grid: { left: 60, right: 30, top: 40, bottom: 30 },
    tooltip: { trigger: 'axis' },
    xAxis: { type: 'category', data: trend.map((x: any) => String(x.day).substring(0, 10)) },
    yAxis: { type: 'value' },
    series: [{ type: 'line', smooth: true, data: trend.map((x: any) => x.avgScore.toFixed(1)) }]
  })
}, { deep: true })

watch(() => monthly.value, async () => {
  await nextTick()
  if (!monthlyChartRef.value || !monthly.value) return
  monthlyChart.value ??= echarts.init(monthlyChartRef.value)
  // 13 条规则画饼图会让标签互相压字（实测）→ 改成横向条形 Top 10，谁多谁少一眼看得出
  const rows = (monthly.value.alertsByRule ?? []).slice()
    .sort((a: any, b: any) => Number(b.count) - Number(a.count)).slice(0, 10).reverse()
  monthlyChart.value.setOption({
    title: { text: '近 30 天预警按规则 Top 10', left: 'center', textStyle: { fontSize: 14 } },
    grid: { left: 12, right: 48, top: 46, bottom: 12, containLabel: true },
    tooltip: { trigger: 'axis', axisPointer: { type: 'shadow' } },
    xAxis: { type: 'value' },
    yAxis: { type: 'category', data: rows.map((x: any) => x.ruleName), axisLabel: { width: 160, overflow: 'truncate' } },
    series: [{
      type: 'bar', barMaxWidth: 16, itemStyle: { color: '#409eff', borderRadius: [0, 4, 4, 0] },
      label: { show: true, position: 'right', fontSize: 12, color: '#606266' },
      data: rows.map((x: any) => Number(x.count) || 0)
    }]
  })
}, { deep: true })

watch(() => split.value, async () => {
  await nextTick()
  if (!splitPieRef.value || !split.value) return
  splitPie.value ??= echarts.init(splitPieRef.value)
  const data = (split.value.byRecommendation ?? []).map((x: any) => ({ name: x.recommendation, value: x.count }))
  splitPie.value.setOption({
    tooltip: { trigger: 'item', formatter: '{b}: {c} 个 Site ({d}%)' },
    legend: { orient: 'vertical', left: 4, top: 'center', itemWidth: 10, textStyle: { fontSize: 12 } },
    series: [{
      type: 'pie', radius: ['46%', '66%'], center: ['68%', '52%'], data,
      label: { show: false }, labelLine: { show: false },
      emphasis: { label: { show: true, fontSize: 13, fontWeight: 'bold', formatter: '{b}\n{c}' } }
    }]
  })
}, { deep: true })

onMounted(() => load('daily'))
onUnmounted(() => {
  weeklyChart.value?.dispose()
  monthlyChart.value?.dispose()
  splitPie.value?.dispose()
})
</script>

<template>
  <PageShell fill title="报表中心" icon="Document"
    sub="日报 / 周报 / 月报 / 容量风险 / 拆分建议报告：按页签切换，明细表可搜索、可翻页">
    <el-tabs v-model="tab" class="ps-tabs" @tab-change="handleTabClick" v-loading="loading">
      <!-- 日报：关键数字 + Site 评分明细 -->
      <el-tab-pane label="日报" name="daily">
        <div class="ps-pane">
          <div class="ps-stat-grid is-compact">
            <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><Warning /></el-icon></div>
              <div><div class="ps-stat-value">{{ todayCount('Red') }}</div><div class="ps-stat-label">今日新发红色预警</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><Bell /></el-icon></div>
              <div><div class="ps-stat-value">{{ todayCount('Yellow') }}</div><div class="ps-stat-label">今日新发黄色预警</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon green"><el-icon><CircleCheck /></el-icon></div>
              <div><div class="ps-stat-value">{{ daily?.resolvedToday ?? 0 }}</div><div class="ps-stat-label">今日已恢复</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><OfficeBuilding /></el-icon></div>
              <div><div class="ps-stat-value">{{ siteRows.length }}</div><div class="ps-stat-label">纳入评分的 Site</div></div></div>
          </div>
          <el-card class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">Site 评分</span>
                <span class="ps-card-sub">按评分降序；明细下钻见「Site 决策中心」</span>
              </div>
            </template>
            <div class="ps-toolbar">
              <el-input v-model="siteKeyword" clearable class="ps-search" placeholder="搜索 Site URL / 建议" @input="sitePage = 1" />
            </div>
            <el-table :data="pagedSiteRows" size="small" empty-text="暂无评分数据">
              <el-table-column prop="url" label="Site" min-width="320" show-overflow-tooltip />
              <el-table-column prop="score" label="评分" width="110" sortable />
              <el-table-column prop="recommendation" label="建议" width="220" />
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="siteRows.length"
                v-model:current-page="sitePage" v-model:page-size="sitePageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <!-- 周报 -->
      <el-tab-pane label="周报" name="weekly">
        <div class="ps-pane">
          <el-row :gutter="12">
            <el-col :span="14">
              <el-card class="ps-card"><div ref="weeklyChartRef" style="height:330px"></div></el-card>
            </el-col>
            <el-col :span="10">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">近 7 天预警按天</span></template>
                <!-- 不设 max-height：行数不多，直接全部显示，避免最后一行被裁一半 -->
                <el-table :data="weekly?.alertsByDay ?? []" size="small" empty-text="暂无数据">
                  <el-table-column prop="day" label="日期" width="120">
                    <template #default="{ row }">{{ String(row.day).substring(0,10) }}</template>
                  </el-table-column>
                  <el-table-column prop="level" label="等级" width="80" />
                  <el-table-column prop="count" label="数量" />
                </el-table>
              </el-card>
            </el-col>
          </el-row>
          <el-card class="ps-card" style="flex:0 0 auto">
            <template #header><span class="ps-card-title">30 天增长最快 Content DB Top 10</span></template>
            <el-table :data="weekly?.topGrowingContentDbs ?? []" size="small" max-height="240" empty-text="本周暂无增长排名（需要连续两次容量采样）">
              <el-table-column prop="dbName" label="数据库" min-width="260" show-overflow-tooltip />
              <el-table-column prop="growth30Gb" label="30 天增长 GB" width="170" />
            </el-table>
          </el-card>
        </div>
      </el-tab-pane>

      <!-- 月报 -->
      <el-tab-pane label="月报" name="monthly">
        <div class="ps-pane">
          <el-row :gutter="12">
            <el-col :span="12">
              <el-card class="ps-card"><div ref="monthlyChartRef" style="height:360px"></div></el-card>
            </el-col>
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">建议动作统计</span></template>
                <el-table :data="monthly?.splitRecommendations ?? []" size="small" empty-text="暂无数据">
                  <el-table-column prop="recommendation" label="建议" min-width="220" />
                  <el-table-column prop="distinctSites" label="涉及 Site 数" width="140" />
                </el-table>
              </el-card>
            </el-col>
          </el-row>
        </div>
      </el-tab-pane>

      <el-tab-pane label="容量月报/季报" name="capreport">
        <div class="ps-pane">
          <div class="ps-toolbar">
            <el-radio-group v-model="capPeriod" size="small" @change="load('capreport')">
              <el-radio-button value="month">月度</el-radio-button>
              <el-radio-button value="quarter">季度</el-radio-button>
            </el-radio-group>
            <span class="ps-card-sub">当前用户</span>
            <el-input-number v-model="capCurrentUsers" :min="1" :step="1000" size="small" style="width:130px" />
            <span class="ps-card-sub">新增目标</span>
            <el-input-number v-model="capAdditionalUsers" :min="1" :step="1000" size="small" style="width:130px" />
            <el-button size="small" @click="load('capreport')">生成</el-button>
            <el-dropdown>
              <el-button size="small" type="primary">导出</el-button>
              <template #dropdown><el-dropdown-menu>
                <el-dropdown-item @click="exportCap('md')">Markdown</el-dropdown-item>
                <el-dropdown-item @click="exportCap('pdf')">PDF</el-dropdown-item>
                <el-dropdown-item @click="exportCap('xlsx')">Excel</el-dropdown-item>
              </el-dropdown-menu></template>
            </el-dropdown>
          </div>
          <template v-if="capReport">
            <el-alert :type="capReport.data?.estimate?.status === 'UNKNOWN' ? 'warning' : 'info'"
              :closable="false" show-icon style="margin-bottom:12px"
              :title="capReport.document?.summary || '报告已生成'" />
            <el-card class="ps-card">
              <template #header><span class="ps-card-title">本期与上期</span></template>
              <el-table :data="capReport.data?.comparisonRows ?? []" size="small">
                <el-table-column label="指标" min-width="180"><template #default="{ row }">{{ row[0] }}</template></el-table-column>
                <el-table-column label="本期" width="130"><template #default="{ row }">{{ row[1] }}</template></el-table-column>
                <el-table-column label="上期" width="130"><template #default="{ row }">{{ row[2] }}</template></el-table-column>
                <el-table-column label="变化" width="130"><template #default="{ row }">{{ row[3] }}</template></el-table-column>
              </el-table>
            </el-card>
            <el-card class="ps-card" style="margin-top:12px">
              <template #header><span class="ps-card-title">容量压力与结论</span></template>
              <el-table :data="capReport.data?.resourcePressure ?? []" size="small">
                <el-table-column prop="layer" label="层" width="90" />
                <el-table-column prop="metric" label="指标" min-width="220" />
                <el-table-column prop="pressure" label="压力" width="100" />
                <el-table-column prop="safeLimit" label="安全阈值" width="110" />
                <el-table-column label="可承载用户" width="130">
                  <template #default="{ row }">{{ row.safeUsers == null ? '不可算' : Number(row.safeUsers).toLocaleString() }}</template>
                </el-table-column>
                <el-table-column label="限制层" width="90"><template #default="{ row }">{{ row.isLimiting ? '是' : '' }}</template></el-table-column>
              </el-table>
            </el-card>
            <el-card class="ps-card" style="margin-top:12px">
              <template #header><span class="ps-card-title">日峰值与可用性</span></template>
              <el-table :data="capReport.data?.daily ?? []" size="small" max-height="300">
                <el-table-column label="日期" width="120"><template #default="{ row }">{{ row[0] }}</template></el-table-column>
                <el-table-column label="峰值用户" width="120"><template #default="{ row }">{{ row[1] }}</template></el-table-column>
                <el-table-column label="峰值 RPS" width="120"><template #default="{ row }">{{ row[2] }}</template></el-table-column>
                <el-table-column label="P95 ms" width="100"><template #default="{ row }">{{ row[3] }}</template></el-table-column>
                <el-table-column label="5xx" width="90"><template #default="{ row }">{{ row[4] }}</template></el-table-column>
              </el-table>
            </el-card>
          </template>
          <el-empty v-else description="点击“生成”读取小时与压测数据" />
        </div>
      </el-tab-pane>

      <!-- 容量风险（原日报下半部分独立成页签：可搜索、可翻页） -->
      <el-tab-pane label="容量风险" name="capacity">
        <div class="ps-pane">
          <div class="ps-stat-grid is-compact">
            <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><Coin /></el-icon></div>
              <div><div class="ps-stat-value">{{ redDbCount }}</div><div class="ps-stat-label">触红线 Content DB</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><DataLine /></el-icon></div>
              <div><div class="ps-stat-value">{{ totalDbGb }}<small> GB</small></div><div class="ps-stat-label">纳入统计总容量</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><Files /></el-icon></div>
              <div><div class="ps-stat-value">{{ dbRows.length }}</div><div class="ps-stat-label">Content DB 数量</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><TrendCharts /></el-icon></div>
              <div><div class="ps-stat-value">{{ growingDbCount }}</div><div class="ps-stat-label">30 天仍在增长</div></div></div>
          </div>
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="dbKeyword" clearable class="ps-search" placeholder="搜索数据库名 / 风险等级" @input="dbPage = 1" />
              <div class="ps-toolbar-right"><span class="ps-card-sub">口径与「日报」一致（当天快照）</span></div>
            </div>
            <el-table :data="pagedDbRows" size="small" empty-text="当天 Content DB 快照暂无数据（中心跑完容量采集后出现）">
              <el-table-column prop="dbName" label="数据库" min-width="300" show-overflow-tooltip />
              <el-table-column prop="sizeGb" label="容量 GB" width="130" sortable />
              <el-table-column prop="growth30Gb" label="30 天增长 GB" width="150" sortable />
              <el-table-column label="风险" width="120">
                <template #default="{ row }">
                  <el-tag :type="row.riskLevel === 'Red' ? 'danger' : row.riskLevel === 'Yellow' ? 'warning' : 'success'">{{ row.riskLevel }}</el-tag>
                </template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="dbRows.length"
                v-model:current-page="dbPage" v-model:page-size="dbPageSize" :page-sizes="[20, 50, 100]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <!-- 拆分报告：左图右表，一屏放得下 -->
      <el-tab-pane label="拆分建议报告" name="split">
        <div class="ps-pane">
          <div class="ps-split-side" style="flex:1 1 auto; min-height:0">
            <el-card class="ps-card">
              <template #header>
                <div class="ps-card-head">
                  <span class="ps-card-title">建议动作分布</span>
                  <span class="ps-card-sub">基准 {{ split ? String(split.asOfDate).substring(0, 10) : '-' }}</span>
                </div>
              </template>
              <div ref="splitPieRef" class="ps-chart-fill" style="min-height:300px" />
            </el-card>
            <el-card class="ps-card">
              <template #header>
                <div class="ps-card-head">
                  <span class="ps-card-title">所有 Site（评分降序）</span>
                  <span class="ps-card-sub">共 {{ split?.totalSites ?? 0 }} 个 · 高优先级 {{ split?.highPriorityCount ?? 0 }} 个</span>
                </div>
              </template>
              <div class="ps-toolbar">
                <el-input v-model="splitKeyword" clearable class="ps-search" placeholder="搜索 Site URL / 建议" @input="splitPage = 1" />
              </div>
              <el-table :data="pagedSplitRows" size="small" empty-text="暂无拆分建议">
                <el-table-column prop="url" label="Site URL" min-width="240" show-overflow-tooltip />
                <el-table-column prop="score" label="总分" width="90" sortable />
                <el-table-column prop="recommendation" label="建议" width="180" />
                <el-table-column prop="capacityScore" label="容量" width="80" />
                <el-table-column prop="trafficScore" label="访问" width="80" />
                <el-table-column prop="slowRequestScore" label="慢请求" width="90" />
                <el-table-column prop="sqlPressureScore" label="SQL 压力" width="100" />
              </el-table>
              <div class="ps-pager">
                <el-pagination background layout="total, sizes, prev, pager, next" :total="splitRows.length"
                  v-model:current-page="splitPage" v-model:page-size="splitPageSize" :page-sizes="[20, 50, 100]" />
              </div>
            </el-card>
          </div>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
