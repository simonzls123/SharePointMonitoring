<script setup lang="ts">
import { ref, computed, onMounted, shallowRef, watch, onUnmounted, nextTick } from 'vue'
import { useRoute } from 'vue-router'
import * as echarts from 'echarts'
import { fetchSiteDecision } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'

const route = useRoute()
const detail = ref<any>(null)
const loading = ref(true)
// 站点已被移除（盘点表无此 id）→ 显示空态而不是留白
const notFound = ref(false)
const trendRef = ref<HTMLDivElement>()
const trendChart = shallowRef<echarts.ECharts>()
const scoreRef = ref<HTMLDivElement>()
const scoreChart = shallowRef<echarts.ECharts>()
const reasons = ref<any[]>([])

// —— 页签与列表 UI（本页原来是 6 段纵向堆叠，实测 2172px 要一直往下拉）——
const tab = ref('overview')
const reasonKeyword = ref('')
const alertKeyword = ref('')
const filteredReasons = computed(() => {
  const k = reasonKeyword.value.trim().toLowerCase()
  if (!k) return reasons.value
  return reasons.value.filter((r: any) =>
    `${categoryName(r.Category)} ${r.Code} ${r.Description}`.toLowerCase().includes(k))
})
const filteredAlerts = computed(() => {
  const k = alertKeyword.value.trim().toLowerCase()
  const all = detail.value?.alerts ?? []
  if (!k) return all
  return all.filter((a: any) => `${a.alertLevel} ${a.summary} ${a.status}`.toLowerCase().includes(k))
})

async function load() {
  loading.value = true
  notFound.value = false
  try {
    detail.value = await fetchSiteDecision(route.params.id as string)
    reasons.value = Array.isArray(detail.value?.reasons) ? detail.value.reasons : []
  } catch (e: any) {
    // 站点已被移除（盘点表里没有这条 id）时不要留白页：显示"站点不存在"空态。
    // 现场场景：清理演示种子站点后，旧书签 /sites/13 直接打开就是这种情况。
    if (e?.response?.status === 404) { detail.value = null; notFound.value = true }
  }
  finally { loading.value = false }
}

function renderCharts() {
  const t = detail.value?.capacityTrend
  if (trendRef.value && t) {
    trendChart.value ??= echarts.init(trendRef.value)
    const items = Array.from(t)
  trendChart.value.setOption({
    title: { text: '容量趋势（最近 30 天）', textStyle: { fontSize: 14 } },
    grid: { left: 50, right: 30, top: 40, bottom: 60 },
    tooltip: { trigger: 'axis' },
    dataZoom: [{ type: 'inside' }, { type: 'slider', height: 18, bottom: 8 }],
    xAxis: { type: 'category', data: items.map((x: any) => String(x.snapshotDate).substring(0, 10)) },
    yAxis: { type: 'value', name: 'GB' },
    series: [{ type: 'line', smooth: true, data: items.map((x: any) => x.storageGb), areaStyle: {} }]
  })
    trendChart.value.resize()
  }

  const st: any = detail.value?.scoreTrend
  if (scoreRef.value && st?.series) {
    scoreChart.value ??= echarts.init(scoreRef.value)
    const items = Array.from(st.series)
  scoreChart.value.setOption({
    title: { text: '风险评分趋势', textStyle: { fontSize: 14 } },
    grid: { left: 50, right: 30, top: 40, bottom: 60 },
    tooltip: { trigger: 'axis' },
    dataZoom: [{ type: 'inside' }, { type: 'slider', height: 18, bottom: 8 }],
    xAxis: { type: 'category', data: items.map((x: any) => String(x.date).substring(0, 10)) },
    yAxis: { type: 'value', name: '评分', max: 150 },
    series: [{ type: 'line', smooth: true, data: items.map((x: any) => x.score),
      markLine: { silent: true, data: [{ yAxis: 85, lineStyle: { color: '#f56c6c' } }, { yAxis: 60, lineStyle: { color: '#e6a23c' } }] } }]
  })
    scoreChart.value.resize()
  }
}

// 图表只在对应页签渲染（非激活页签容器尺寸为 0，直接 init 会得到 0 宽图）
watch([() => detail.value?.capacityTrend, () => detail.value?.scoreTrend], () => nextTick(renderCharts), { deep: true, flush: 'post' })
watch(tab, () => nextTick(renderCharts))

function changeBadge(v: number | null | undefined) {
  if (v == null) return { text: '—', color: '#909399' }
  if (v > 0) return { text: `↑ +${v}`, color: '#f56c6c' }   // 恶化
  if (v < 0) return { text: `↓ ${v}`, color: '#67c23a' }    // 缓解
  return { text: '持平', color: '#909399' }
}

onMounted(load)
onUnmounted(() => { trendChart.value?.dispose(); scoreChart.value?.dispose() })

function alertType(level?: string) { return level === 'Red' ? 'danger' : level === 'Yellow' ? 'warning' : 'info' }
function categoryName(c?: string) {
  const map: Record<string, string> = { Capacity: '容量', Growth: '增长', Traffic: '访问', SlowRequest: '慢请求', SqlPressure: 'SQL 压力', Operation: '运维窗口', Governance: '治理' }
  return c ? map[c] || c : ''
}
</script>

<template>
  <PageShell :title="detail?.site?.url || 'Site 详情'" icon="OfficeBuilding" sub="容量/增长/访问/慢请求/SQL 压力评分拆解与治理建议">
    <template #actions>
      <el-button size="small" @click="$router.back()">返回</el-button>
      <el-button size="small" @click="load?.()">刷新</el-button>
    </template>
    <template v-if="detail">
      <el-tabs v-model="tab" class="ps-tabs">
        <!-- 概览：基础信息 + 评分拆解 -->
        <el-tab-pane label="概览" name="overview">
          <div class="ps-pane">
            <el-descriptions :column="3" border>
              <el-descriptions-item label="Site URL">{{ detail.site.url }}</el-descriptions-item>
              <el-descriptions-item label="Content DB">{{ detail.site.contentDb }}</el-descriptions-item>
              <el-descriptions-item label="Owner">{{ detail.site.owner }}</el-descriptions-item>
            </el-descriptions>

            <el-card class="ps-card" v-if="detail.score">
              <template #header>
                <div class="ps-card-head">
                  <span class="ps-card-title">评分拆解（总分 {{ detail.score.totalScore }}）</span>
                  <el-tag :type="detail.score.totalScore > 85 ? 'danger' : detail.score.totalScore > 60 ? 'warning' : 'success'">{{ detail.score.recommendation }}</el-tag>
                </div>
              </template>
              <el-row :gutter="12">
                <el-col :span="6"><el-statistic title="容量" :value="detail.score.capacityScore" /></el-col>
                <el-col :span="6"><el-statistic title="增长" :value="detail.score.growthScore" /></el-col>
                <el-col :span="6"><el-statistic title="访问" :value="detail.score.trafficScore" /></el-col>
                <el-col :span="6"><el-statistic title="慢请求" :value="detail.score.slowRequestScore" /></el-col>
              </el-row>
              <el-row :gutter="12" style="margin-top:12px">
                <el-col :span="6"><el-statistic title="SQL 压力" :value="detail.score.sqlPressureScore" /></el-col>
                <el-col :span="6"><el-statistic title="运维窗口" :value="detail.score.operationScore" /></el-col>
                <el-col :span="6"><el-statistic title="治理复杂度" :value="detail.score.governanceScore" /></el-col>
              </el-row>
              <el-alert v-if="detail.recommendationReason" type="info" :closable="false" :title="detail.recommendationReason" style="margin-top:16px" />
            </el-card>
          </div>
        </el-tab-pane>

        <!-- 评分依据：可搜索 -->
        <el-tab-pane name="reasons">
          <template #label>
            <span class="ps-tab-label">评分依据
              <el-tag size="small" round class="ps-tab-badge">{{ reasons.length }}</el-tag>
            </span>
          </template>
          <el-card class="ps-card site-detail-tall">
            <div class="ps-toolbar">
              <el-input v-model="reasonKeyword" clearable class="ps-search" placeholder="搜索类别 / 代码 / 说明" />
              <div class="ps-toolbar-right"><span class="ps-card-sub">共 {{ filteredReasons.length }} 条</span></div>
            </div>
            <el-table :data="filteredReasons" size="small" empty-text="暂无评分依据">
              <el-table-column label="类别" width="120">
                <template #default="{ row }">{{ categoryName(row.Category) }}</template>
              </el-table-column>
              <el-table-column prop="Code" label="代码" width="170" show-overflow-tooltip />
              <el-table-column prop="Description" label="说明" min-width="260" show-overflow-tooltip />
              <el-table-column prop="TriggerValue" label="触发值" width="120" />
              <el-table-column prop="Threshold" label="阈值" width="120" />
              <el-table-column prop="Points" label="分值" width="90" sortable />
            </el-table>
          </el-card>
        </el-tab-pane>

        <!-- 趋势：两张图并排 -->
        <el-tab-pane label="趋势" name="trend">
          <el-row :gutter="16">
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header>
                  <div class="ps-card-head">
                    <span class="ps-card-title">风险评分趋势</span>
                    <span class="ps-card-sub">近 7 天：<strong :style="{ color: changeBadge(detail.scoreTrend?.change7d).color }">{{ changeBadge(detail.scoreTrend?.change7d).text }}</strong>
                      ｜近 30 天：<strong :style="{ color: changeBadge(detail.scoreTrend?.change30d).color }">{{ changeBadge(detail.scoreTrend?.change30d).text }}</strong></span>
                  </div>
                </template>
                <div v-if="detail.scoreTrend?.series?.length" ref="scoreRef" style="height:340px"></div>
                <el-empty v-else description="暂无评分趋势数据" />
              </el-card>
            </el-col>
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">容量趋势（最近 30 天）</span></template>
                <div v-if="detail.capacityTrend" ref="trendRef" style="height:340px"></div>
                <el-empty v-else description="暂无容量趋势数据" />
              </el-card>
            </el-col>
          </el-row>
        </el-tab-pane>

        <!-- 压力与预警 -->
        <el-tab-pane name="alerts">
          <template #label>
            <span class="ps-tab-label">压力与预警
              <el-tag size="small" round class="ps-tab-badge">{{ (detail.alerts ?? []).length }}</el-tag>
            </span>
          </template>
          <div class="ps-pane">
            <el-card class="ps-card" v-if="detail.contentDbPressure">
              <template #header><span class="ps-card-title">所属 Content DB 压力</span></template>
              <el-descriptions :column="4" border>
                <el-descriptions-item label="当前容量">{{ detail.contentDbPressure.sizeGb }} GB</el-descriptions-item>
                <el-descriptions-item label="90 天预测">{{ detail.contentDbPressure.projectedGb }} GB</el-descriptions-item>
                <el-descriptions-item label="风险等级">{{ detail.contentDbPressure.riskLevel }}</el-descriptions-item>
                <el-descriptions-item label="备份耗时">{{ detail.contentDbPressure.backupDurationMin }} 分钟</el-descriptions-item>
              </el-descriptions>
            </el-card>

            <el-card class="ps-card site-detail-tall">
              <template #header><span class="ps-card-title">相关预警</span></template>
              <div class="ps-toolbar">
                <el-input v-model="alertKeyword" clearable class="ps-search" placeholder="搜索等级 / 摘要 / 状态" />
                <div class="ps-toolbar-right"><span class="ps-card-sub">共 {{ filteredAlerts.length }} 条</span></div>
              </div>
              <el-table :data="filteredAlerts" size="small" empty-text="该 Site 暂无预警">
                <el-table-column label="等级" width="90">
                  <template #default="{ row }"><el-tag :type="alertType(row.alertLevel)">{{ row.alertLevel }}</el-tag></template>
                </el-table-column>
                <el-table-column prop="summary" label="摘要" min-width="260" show-overflow-tooltip />
                <el-table-column prop="currentValue" label="当前值" width="150" show-overflow-tooltip />
                <el-table-column prop="thresholdValue" label="阈值" width="100" />
                <el-table-column prop="status" label="状态" width="120" />
                <el-table-column prop="lastTriggeredAt" label="最近触发" width="130" />
              </el-table>
            </el-card>
          </div>
        </el-tab-pane>
      </el-tabs>
    </template>
    <el-empty v-else-if="notFound" description="站点不存在或已被移除（可能是旧书签；站点列表里已没有这个 id）" />
  </PageShell>
</template>

<style scoped>
/* 站点详情里的长表格内部滚动：整页不超过一屏（原来 6 段纵向堆叠实测 2172px） */
.site-detail-tall :deep(.el-table .el-table__body-wrapper) { max-height: calc(100vh - 600px); overflow-y: auto; }
</style>
