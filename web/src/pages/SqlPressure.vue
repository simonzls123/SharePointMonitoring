<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { fetchSqlOverview, fetchSqlTopQueries, fetchSqlIndexHealth, fetchSqlAg } from '@/api/monitoring'
import { useAutoRefresh } from '@/composables/useAutoRefresh'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'
const data = ref<any>({ connections: [], requests: [], waits: [], io: [] })
const topQueries = ref<any[]>([])
const topQueryCollectTime = ref<string | null>(null)
const indexHealth = ref<any[]>([])
const ag = ref<any[]>([])
const loading = ref(false)
async function load() {
  loading.value = true
  try {
    const [ov, tq, ih, a] = await Promise.all([
      fetchSqlOverview().catch(() => ({ connections: [], requests: [], waits: [], io: [] })),
      fetchSqlTopQueries(15).catch(() => ({ items: [] })),
      fetchSqlIndexHealth().catch(() => ({ items: [] })),
      fetchSqlAg().catch(() => ({ items: [] })),
    ])
    data.value = ov
    topQueries.value = tq.items || []
    topQueryCollectTime.value = tq.collectTime || null
    indexHealth.value = ih.items || []
    ag.value = a.items || []
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
const { intervalSeconds } = useAutoRefresh(load, 0)
// —— 页签与列表 UI 状态（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('conn')
const sqlKeyword = ref(''); const sqlPage = ref(1); const sqlPageSize = ref(10)
const idxKeyword = ref(''); const idxPage = ref(1); const idxPageSize = ref(10)
const filteredSql = computed(() => {
  const k = sqlKeyword.value.trim().toLowerCase()
  if (!k) return topQueries.value
  return topQueries.value.filter((q: any) => `${q.databaseName} ${q.sqlText}`.toLowerCase().includes(k))
})
const pagedSql = computed(() => filteredSql.value.slice((sqlPage.value - 1) * sqlPageSize.value, sqlPage.value * sqlPageSize.value))
const filteredIdx = computed(() => {
  const k = idxKeyword.value.trim().toLowerCase()
  if (!k) return indexHealth.value
  return indexHealth.value.filter((x: any) => `${x.kind} ${x.databaseName} ${x.objectName}`.toLowerCase().includes(k))
})
const pagedIdx = computed(() => filteredIdx.value.slice((idxPage.value - 1) * idxPageSize.value, idxPage.value * idxPageSize.value))
const staleRows = computed(() => freshnessRows().filter((r: any) => r.lagSeconds > normalLagSeconds(r.kind)))
const topQueryAgeMinutes = computed(() => {
  if (!topQueryCollectTime.value) return null
  const value = /(?:Z|[+-]\d{2}:\d{2})$/i.test(topQueryCollectTime.value) ? topQueryCollectTime.value : topQueryCollectTime.value + 'Z'
  const ms = Date.now() - new Date(value).getTime()
  return Number.isFinite(ms) ? Math.max(0, Math.round(ms / 60000)) : null
})
function agTag(h?: string) { return h === 'HEALTHY' ? 'success' : h === 'NOT_HEALTHY' ? 'danger' : 'warning' }
function kindTag(k?: string) { return k === 'Missing' ? 'warning' : k === 'Fragmented' ? 'info' : 'danger' }
// AC-15/AC-13：展示每目标最新完整批次的新鲜度（采集时间 + 延迟秒数），过期标红而非伪装健康。
function freshnessRows(): any[] {
  const f = data.value.freshness
  if (!f) return []
  return (['connections', 'requests', 'waits', 'io'] as const).flatMap(kind =>
    (f[kind] || []).map((item: any) => ({
      serverId: item.serverId,
      kind,
      collectTime: item.collectTime,
      lagSeconds: item.lagSeconds
    }))
  )
}
const fmtTime = fmtDateTime
// Wait 数据本身就是 5 分钟桶，最新桶通常会滞后 5-10 分钟；不能用 1 分钟数据的 5 分钟门禁误报。
function normalLagSeconds(kind: string) { return kind === 'waits' ? 900 : 300 }
function kindText(kind: string) {
  return ({ connections: '连接', requests: '请求/阻塞', waits: 'Wait 5m', io: '文件 I/O' } as Record<string, string>)[kind] || kind
}
function staleType(kind: string, lag: number) {
  const limit = normalLagSeconds(kind)
  return lag > limit ? 'danger' : lag > Math.max(60, limit / 2) ? 'warning' : 'success'
}
function staleText(kind: string, lag: number) {
  return lag > normalLagSeconds(kind) ? '数据过期' : lag > Math.max(60, normalLagSeconds(kind) / 2) ? '延迟' : '正常'
}
onMounted(load)
</script>

<template>
  <PageShell title="SQL 压力分析" icon="Coin"
    sub="连接/请求/阻塞、等待与 I/O、Top SQL、索引健康与 AlwaysOn 分页签查看；列表可搜索、可翻页">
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
      <el-tab-pane name="conn">
        <template #label>
          <span class="ps-tab-label">连接与阻塞
            <el-tag v-if="staleRows.length" size="small" round type="warning" class="ps-tab-badge">{{ staleRows.length }} 延迟</el-tag>
          </span>
        </template>
        <div class="ps-pane">
    <el-table v-if="freshnessRows().length" :data="freshnessRows()" size="small">
      <el-table-column prop="serverId" label="SQL 目标" width="120" />
      <el-table-column label="类型" width="120">
        <template #default="{ row }">{{ kindText(row.kind) }}</template>
      </el-table-column>
      <el-table-column label="最近完整批次" min-width="190">
        <template #default="{ row }">{{ fmtTime(row.collectTime) }}</template>
      </el-table-column>
      <el-table-column label="延迟" width="110">
        <template #default="{ row }">
          <el-tag size="small" :type="staleType(row.kind, row.lagSeconds)">{{ row.lagSeconds }} s</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="状态" width="100">
        <template #default="{ row }">
          <el-tag size="small" :type="staleType(row.kind, row.lagSeconds)">{{ staleText(row.kind, row.lagSeconds) }}</el-tag>
        </template>
      </el-table-column>
    </el-table>
    <el-row :gutter="16">
      <el-col :span="12">
        <el-card class="ps-card">
          <template #header><span class="ps-card-title">连接数（按数据库）</span></template>
          <el-table :data="data.connections" size="small">
            <el-table-column prop="database" label="数据库" />
            <el-table-column prop="total" label="连接数" width="120" sortable />
          </el-table>
        </el-card>
      </el-col>
      <el-col :span="12">
        <el-card class="ps-card">
          <template #header><span class="ps-card-title">活跃请求与阻塞</span></template>
          <el-table :data="data.requests" size="small">
            <el-table-column prop="databaseName" label="数据库" />
            <el-table-column prop="activeRequests" label="活跃" width="80" />
            <el-table-column prop="blockedSessions" label="阻塞" width="80" />
            <el-table-column prop="maxBlockingSeconds" label="最大阻塞秒" width="120" sortable />
          </el-table>
        </el-card>
      </el-col>
    </el-row>
        </div>
      </el-tab-pane>

      <el-tab-pane name="wait">
        <template #label><span class="ps-tab-label">等待与 I/O</span></template>
        <div class="ps-pane">
          <el-row :gutter="16">
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">Wait Stats Top</span></template>
                <el-table :data="data.waits" size="small">
                  <el-table-column prop="waitType" label="Wait 类型" />
                  <el-table-column prop="waitTimeMsDelta" label="等待 ms" width="140" sortable />
                  <el-table-column prop="waitingTasksDelta" label="任务数" width="100" />
                </el-table>
              </el-card>
            </el-col>
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header><span class="ps-card-title">文件 I/O 延迟</span></template>
                <el-table :data="data.io" size="small">
                  <el-table-column prop="databaseName" label="数据库" />
                  <el-table-column prop="fileType" label="文件" width="80" />
                  <el-table-column prop="readLatencyMs" label="读 ms" width="100" sortable />
                  <el-table-column prop="writeLatencyMs" label="写 ms" width="100" sortable />
                </el-table>
              </el-card>
            </el-col>
          </el-row>
        </div>
      </el-tab-pane>

      <el-tab-pane name="topsql">
        <template #label>
          <span class="ps-tab-label">Top SQL <el-tag size="small" round class="ps-tab-badge">{{ filteredSql.length }}</el-tag></span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="sqlKeyword" clearable class="ps-search" placeholder="搜索数据库 / SQL 文本" @input="sqlPage = 1" />
              <div class="ps-toolbar-right">
                <span class="ps-card-sub">按累计 CPU 排序</span>
                <span v-if="topQueryCollectTime" class="ps-card-sub">
                  最近批次 {{ fmtTime(topQueryCollectTime) }}
                  <el-tag size="small" :type="topQueryAgeMinutes !== null && topQueryAgeMinutes > 120 ? 'danger' : 'success'">
                    {{ topQueryAgeMinutes === null ? '—' : topQueryAgeMinutes + ' 分钟前' }}
                  </el-tag>
                </span>
              </div>
            </div>
            <el-table :data="pagedSql" size="small" empty-text="暂无数据（需 SqlCollector 采集 dm_exec_query_stats）">
              <el-table-column prop="databaseName" label="数据库" width="160" />
              <el-table-column prop="sqlText" label="SQL 文本" min-width="300" show-overflow-tooltip />
              <el-table-column prop="executionCount" label="执行次数" width="100" sortable />
              <el-table-column prop="totalWorkerTimeMs" label="累计CPU ms" width="120" sortable />
              <el-table-column prop="avgElapsedTimeMs" label="平均耗时 ms" width="120" sortable />
              <el-table-column label="执行计划" width="90">
                <template #default="{ row }"><el-tag v-if="row.hasPlan" size="small" type="success">有</el-tag><span v-else>—</span></template>
              </el-table-column>
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredSql.length"
                v-model:current-page="sqlPage" v-model:page-size="sqlPageSize" :page-sizes="[10, 20, 50]" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="idx">
        <template #label><span class="ps-tab-label">索引与可用性</span></template>
        <div class="ps-pane">
          <el-card class="ps-card sql-idx-card" style="flex:1 1 auto; min-height:0">
            <div class="ps-toolbar">
              <el-input v-model="idxKeyword" clearable class="ps-search" placeholder="搜索类型 / 数据库 / 对象" @input="idxPage = 1" />
            </div>
            <el-table :data="pagedIdx" size="small" empty-text="暂无数据">
              <el-table-column label="类型" width="110">
                <template #default="{ row }"><el-tag size="small" :type="kindTag(row.kind)">{{ row.kind }}</el-tag></template>
              </el-table-column>
              <el-table-column prop="databaseName" label="数据库" width="140" />
              <el-table-column prop="objectName" label="对象" min-width="160" show-overflow-tooltip />
              <el-table-column prop="metric" label="指标" width="100" sortable />
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredIdx.length"
                v-model:current-page="idxPage" v-model:page-size="idxPageSize" :page-sizes="[10, 20, 50]" />
            </div>
          </el-card>
          <!-- AG 通常为空或几行，固定高度贴底，避免把索引表挤出首屏（现场：索引表有数据后整页 1068px 需要滚动） -->
          <el-card class="ps-card" style="flex:0 0 auto">
            <template #header><span class="ps-card-title">AlwaysOn AG 副本</span></template>
            <el-table :data="ag" size="small" empty-text="未启用 AlwaysOn 或暂无数据">
              <el-table-column prop="replicaServer" label="副本" width="140" />
              <el-table-column prop="role" label="角色" width="90" />
              <el-table-column label="同步健康">
                <template #default="{ row }"><el-tag size="small" :type="agTag(row.synchronizationHealth)">{{ row.synchronizationHealth }}</el-tag></template>
              </el-table-column>
              <el-table-column prop="redoQueueKb" label="redo KB" width="100" sortable />
            </el-table>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
<style scoped>
/* 索引与可用性：索引明细较长时在表格内部滚动，AG 卡片保持可见，整页不超过一屏
   （现场实测：索引表有 10 行后整页 1068px，分页器被顶到屏幕外）
   注意必须用 :deep()——scoped 只会给本组件模板里的元素打 data-v，el-table 内部的
   .el-table__body-wrapper 由子组件渲染，直接写选择器匹配不到（第一版就是这么失效的）。 */
.sql-idx-card :deep(.el-table .el-table__body-wrapper) { max-height: calc(100vh - 660px); overflow-y: auto; }
</style>

