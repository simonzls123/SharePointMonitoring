<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted, shallowRef, watch } from 'vue'
import * as echarts from 'echarts'
import { fetchOverview } from '@/api/monitoring'
import { useRouter } from 'vue-router'
import { useAutoRefresh } from '@/composables/useAutoRefresh'
import PageShell from '@/components/PageShell.vue'
import { ageMinutes, fmtShort as fmtHeartbeat } from '@/utils/time'

const router = useRouter()
const data = ref<any>({ redAlertCount: 0, yellowAlertCount: 0, servers: [], topRiskContentDbs: [], topRiskSites: [], topSlowRequests: [] })
const loading = ref(true)
const chartRef = ref<HTMLDivElement>()
const chart = shallowRef<echarts.ECharts>()

// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('overview')
const srvKeyword = ref(''); const srvPage = ref(1); const srvPageSize = ref(10)
const dbKeyword = ref(''); const dbPage = ref(1); const dbPageSize = ref(10)
const slowKeyword = ref(''); const slowPage = ref(1); const slowPageSize = ref(10)

const servers = computed(() => {
  const k = srvKeyword.value.trim().toLowerCase()
  const all = data.value?.servers ?? []
  return k ? all.filter((s: any) => `${s.serverName} ${s.serverRole} ${s.status}`.toLowerCase().includes(k)) : all
})
const pagedServers = computed(() => servers.value.slice((srvPage.value - 1) * srvPageSize.value, srvPage.value * srvPageSize.value))

const riskDbs = computed(() => {
  const k = dbKeyword.value.trim().toLowerCase()
  const all = data.value?.topRiskContentDbs ?? []
  return k ? all.filter((d: any) => `${d.dbName} ${d.riskLevel}`.toLowerCase().includes(k)) : all
})
const pagedRiskDbs = computed(() => riskDbs.value.slice((dbPage.value - 1) * dbPageSize.value, dbPage.value * dbPageSize.value))

const slowRequests = computed(() => {
  const k = slowKeyword.value.trim().toLowerCase()
  const all = data.value?.topSlowRequests ?? []
  return k ? all.filter((r: any) => `${r.url} ${r.requestType}`.toLowerCase().includes(k)) : all
})
const pagedSlowRequests = computed(() => slowRequests.value.slice((slowPage.value - 1) * slowPageSize.value, slowPage.value * slowPageSize.value))

// 服务器健康按**心跳时效**判定：库里的 status 是最后一次上报值，agent 掉线后不会自己变（现场有 6 月心跳仍显示 Healthy）
const STALE_AFTER_MINUTES = 10
function isAlive(s: any) { return ageMinutes(s?.lastHeartbeat) <= STALE_AFTER_MINUTES }
function livenessLabel(s: any) {
  if (!s?.lastHeartbeat) return '无心跳'
  return isAlive(s) ? '在线' : '心跳过期'
}
function livenessType(s: any) {
  if (!s?.lastHeartbeat) return 'info'
  return isAlive(s) ? 'success' : 'danger'
}
const offlineCount = computed(() => (data.value?.servers ?? []).filter((s: any) => !isAlive(s)).length)
const riskDbCount = computed(() => (data.value?.topRiskContentDbs ?? []).filter((d: any) => d.riskLevel === 'Red').length)

async function load() {
  loading.value = true
  try { data.value = await fetchOverview() }
  catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
const { intervalSeconds } = useAutoRefresh(load, 0)

function statusType(s?: string) { return s === 'Online' ? 'success' : s === 'Offline' ? 'danger' : 'warning' }
function goSite(id?: number) { if (id) router.push(`/sites/${id}`) }

watch(() => data.value?.topRiskSites, () => {
  if (!chartRef.value) return
  chart.value ??= echarts.init(chartRef.value)
  const top = data.value?.topRiskSites ?? []
  chart.value.setOption({
    title: { text: 'Top 风险 Site 评分', left: 'center', textStyle: { fontSize: 14 } },
    // containLabel=true：轴标签自动撑出边距，站点 URL 再长也不会被裁掉（实测 left:150 仍会截断首字）
    grid: { left: 20, right: 40, top: 40, bottom: 20, containLabel: true },
    xAxis: { type: 'value', max: 150 },
    yAxis: { type: 'category', data: top.map((x: any) => x.url), axisLabel: { width: 260, overflow: 'truncate' } },
    tooltip: { trigger: 'axis' },
    series: [{ type: 'bar', data: top.map((x: any) => ({ value: x.score, itemStyle: { color: x.score > 85 ? '#f56c6c' : x.score > 60 ? '#e6a23c' : '#67c23a' } })) }]
  })
}, { deep: true })

onMounted(load)
onUnmounted(() => chart.value?.dispose())
</script>

<template>
  <PageShell title="运维总览" icon="Odometer" sub="预警、服务器健康、容量风险与慢请求一屏总览；每个页签内的列表都可搜索、可翻页">
    <template #actions>
      <span style="color:#909399;font-size:13px">自动刷新</span>
      <el-select v-model="intervalSeconds" size="small" style="width:110px">
        <el-option :value="0" label="关闭" />
        <el-option :value="30" label="30 秒" />
        <el-option :value="60" label="60 秒" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs" v-loading="loading">
      <el-tab-pane name="overview">
        <template #label><span class="ps-tab-label">概览</span></template>
        <div class="ps-pane">
          <div class="ps-stat-grid">
            <div class="ps-stat-card">
              <div class="ps-stat-icon red"><el-icon><Warning /></el-icon></div>
              <div><div class="ps-stat-value">{{ data.redAlertCount }}</div><div class="ps-stat-label">红色预警</div></div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon orange"><el-icon><Bell /></el-icon></div>
              <div><div class="ps-stat-value">{{ data.yellowAlertCount }}</div><div class="ps-stat-label">黄色预警</div></div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon blue"><el-icon><Monitor /></el-icon></div>
              <div><div class="ps-stat-value">{{ data.wfe?.length ?? 0 }}<small> / {{ data.servers?.length ?? 0 }}</small></div><div class="ps-stat-label">WFE 节点 / 服务器总数</div></div>
            </div>
            <div class="ps-stat-card">
              <div class="ps-stat-icon indigo"><el-icon><DataLine /></el-icon></div>
              <div><div class="ps-stat-value">{{ offlineCount }}<small> 台异常</small></div><div class="ps-stat-label">服务器健康</div></div>
            </div>
          </div>

          <el-card class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">Top 风险 Site</span>
                <span class="ps-card-sub">按评分排序；站点明细见「Site 决策中心」</span>
              </div>
            </template>
            <div ref="chartRef" style="height:320px"></div>
          </el-card>

          <div class="ps-chip-row">
            <div class="ps-chip" @click="tab = 'servers'">服务器健康 <b>{{ data.servers?.length ?? 0 }}</b></div>
            <div class="ps-chip" @click="tab = 'risk'">Content DB 风险 <b>{{ riskDbCount }}</b></div>
            <div class="ps-chip" @click="tab = 'slow'">慢请求 <b>{{ data.topSlowRequests?.length ?? 0 }}</b></div>
          </div>
        </div>
      </el-tab-pane>

      <el-tab-pane name="servers">
        <template #label>
          <span class="ps-tab-label">服务器健康
            <el-tag v-if="offlineCount > 0" size="small" round type="warning" class="ps-tab-badge">{{ offlineCount }} 异常</el-tag>
            <el-tag v-else size="small" round type="success" class="ps-tab-badge">{{ servers.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="srvKeyword" clearable class="ps-search" placeholder="搜索服务器名 / 角色 / 状态" @input="srvPage = 1" />
            </div>
            <el-table :data="pagedServers" size="small">
              <el-table-column prop="serverName" label="服务器" min-width="200" />
              <el-table-column prop="serverRole" label="角色" width="120" />
              <el-table-column label="状态" width="130">
                <template #default="{ row }">
                  <el-tooltip :content="`库内状态=${row.status ?? '-'}；最近心跳=${row.lastHeartbeat ?? '-'}`" placement="top">
                    <el-tag :type="livenessType(row)">{{ livenessLabel(row) }}</el-tag>
                  </el-tooltip>
                </template>
              </el-table-column>
              <el-table-column label="最近心跳" width="150">
                <template #default="{ row }">{{ fmtHeartbeat(row.lastHeartbeat) }}</template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="servers.length"
                v-model:current-page="srvPage" v-model:page-size="srvPageSize" :page-sizes="[10, 20, 50]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="risk">
        <template #label>
          <span class="ps-tab-label">容量风险
            <el-tag v-if="riskDbCount > 0" size="small" round type="danger" class="ps-tab-badge">{{ riskDbCount }} 触红线</el-tag>
            <el-tag v-else size="small" round class="ps-tab-badge">{{ riskDbs.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="dbKeyword" clearable class="ps-search" placeholder="搜索 Content DB / 风险等级" @input="dbPage = 1" />
            </div>
            <el-table :data="pagedRiskDbs" size="small" empty-text="暂无数据">
              <el-table-column prop="dbName" label="Content DB" min-width="200" />
              <el-table-column prop="sizeGb" label="容量 GB" width="110" sortable />
              <el-table-column prop="projectedGb" label="90 天预测 GB" width="140" sortable />
              <el-table-column label="触红线" width="120">
                <template #default="{ row }">
                  <span v-if="row.daysToRedThreshold === 0" style="color:#f56c6c">已超限</span>
                  <span v-else-if="row.daysToRedThreshold != null" :style="{ color: row.daysToRedThreshold <= 60 ? '#e6a23c' : '#909399' }">约 {{ row.daysToRedThreshold }} 天</span>
                  <span v-else style="color:#909399">—</span>
                </template>
              </el-table-column>
              <el-table-column label="风险" width="100">
                <template #default="{ row }"><el-tag :type="row.riskLevel==='Red'?'danger':row.riskLevel==='Yellow'?'warning':'success'">{{ row.riskLevel }}</el-tag></template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="riskDbs.length"
                v-model:current-page="dbPage" v-model:page-size="dbPageSize" :page-sizes="[10, 20, 50]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="slow">
        <template #label>
          <span class="ps-tab-label">慢请求 <el-tag size="small" round class="ps-tab-badge">{{ slowRequests.length }}</el-tag></span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="slowKeyword" clearable class="ps-search" placeholder="搜索 Site URL / 请求类型" @input="slowPage = 1" />
            </div>
            <el-table :data="pagedSlowRequests" size="small" empty-text="暂无数据">
              <el-table-column prop="url" label="Site URL" min-width="300" />
              <el-table-column prop="requestType" label="类型" width="120" />
              <el-table-column prop="p95Ms" label="P95 ms" width="110" sortable />
              <el-table-column prop="p99Ms" label="P99 ms" width="110" sortable />
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="slowRequests.length"
                v-model:current-page="slowPage" v-model:page-size="slowPageSize" :page-sizes="[10, 20, 50]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
