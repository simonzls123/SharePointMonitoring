<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { fetchSpAuditOverview, fetchSpAudit, fetchViewHeat } from '@/api/monitoring'
import { useAutoRefresh } from '@/composables/useAutoRefresh'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'

const overview = ref<any>({ byCategory: [], topUsers: [], topDocs: [], sensitive: [], total: 0 })
const heat = ref<any>({ totalViews: 0, distinctUsers: 0, distinctDocs: 0, topDocs: [], topUsers: [] })
const items = ref<any[]>([])
const total = ref(0)
const loading = ref(false)
const page = ref(1)
const pageSize = ref(50)
const filters = ref<{ user?: string; category?: string; doc?: string }>({})
const windowMinutes = ref(1440)

// —— 页签与本地筛选（2026-09-22：整页改页签 + 该有搜索的加搜索、该分页的分页）
const tab = ref('overview')
const catKeyword = ref('')
const heatDocKeyword = ref('')
const heatUserKeyword = ref('')

const byCategory = computed(() => {
  const k = catKeyword.value.trim().toLowerCase()
  const all = overview.value?.byCategory ?? []
  return k ? all.filter((x: any) => String(x.category ?? '').toLowerCase().includes(k)) : all
})
const heatDocs = computed(() => {
  const k = heatDocKeyword.value.trim().toLowerCase()
  const all = heat.value?.topDocs ?? []
  return k ? all.filter((x: any) => String(x.doc ?? '').toLowerCase().includes(k)) : all
})
const heatUsers = computed(() => {
  const k = heatUserKeyword.value.trim().toLowerCase()
  const all = heat.value?.topUsers ?? []
  return k ? all.filter((x: any) => String(x.user ?? '').toLowerCase().includes(k)) : all
})

async function load() {
  loading.value = true
  try {
    const [ov, list, vh] = await Promise.all([
      fetchSpAuditOverview(windowMinutes.value),
      fetchSpAudit({ ...filters.value, withinMinutes: windowMinutes.value, page: page.value, pageSize: pageSize.value }),
      fetchViewHeat(windowMinutes.value).catch(() => ({ topDocs: [], topUsers: [], totalViews: 0, distinctUsers: 0, distinctDocs: 0 })),
    ])
    overview.value = ov
    items.value = list.items || []
    total.value = list.total || 0
    heat.value = vh
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
const { intervalSeconds } = useAutoRefresh(load, 0)
const fmt = fmtDateTime
function onPage(p: number) { page.value = p; load() }
function onSize(s: number) { pageSize.value = s; page.value = 1; load() }
function search() { page.value = 1; load() }
function catTag(c?: string) {
  if (c === '删除' || c === '权限/共享变更') return 'danger'
  if (c === '编辑/新建' || c === '移动' || c === '复制') return 'warning'
  if (c === '查看') return 'info'
  return ''
}
onMounted(load)
</script>

<template>
  <PageShell title="用户操作审计" icon="View"
    sub="数据来自 SharePoint 审计日志（SPAuditQuery），对象级记录用户对文件的操作；可按时间窗与关键字筛选并分页">
    <template #actions>
      <el-select v-model="windowMinutes" size="small" style="width:130px" @change="search">
        <el-option :value="60" label="近 1 小时" />
        <el-option :value="1440" label="近 24 小时" />
        <el-option :value="10080" label="近 7 天" />
        <el-option :value="43200" label="近 30 天" />
      </el-select>
      <span style="color:#909399;font-size:13px">自动刷新</span>
      <el-select v-model="intervalSeconds" size="small" style="width:110px">
        <el-option :value="0" label="不刷新" />
        <el-option :value="30" label="30 秒" />
        <el-option :value="60" label="60 秒" />
      </el-select>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs">
      <el-tab-pane name="overview">
        <template #label><span class="ps-tab-label">概览</span></template>
        <div class="ps-pane">
          <div class="ps-stat-grid">
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><Document /></el-icon></div>
              <div><div class="ps-stat-value">{{ overview.total }}</div><div class="ps-stat-label">审计事件总数</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><User /></el-icon></div>
              <div><div class="ps-stat-value">{{ overview.topUsers?.length || 0 }}</div><div class="ps-stat-label">活跃操作用户</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon red"><el-icon><Warning /></el-icon></div>
              <div><div class="ps-stat-value">{{ overview.sensitive?.length || 0 }}</div><div class="ps-stat-label">敏感事件（删除/权限）</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon green"><el-icon><View /></el-icon></div>
              <div><div class="ps-stat-value">{{ heat.totalViews }}</div><div class="ps-stat-label">访问次数（View 聚合）</div></div></div>
          </div>

          <el-alert type="info" :closable="false" show-icon
            title="审计不区分『查看』与『下载』；启用 View 审计会显著增大内容库，建议仅对高敏感站点开启。" />

          <el-row :gutter="16">
            <el-col :span="8">
              <el-card class="ps-card audit-mini">
                <template #header>
                  <div class="ps-card-head">
                    <span class="ps-card-title">动作分布</span>
                    <el-input v-model="catKeyword" size="small" clearable placeholder="筛选动作" style="width:140px;margin-left:auto" />
                  </div>
                </template>
                <el-table :data="byCategory" size="small" empty-text="暂无数据">
                  <el-table-column prop="category" label="动作" />
                  <el-table-column prop="count" label="次数" width="100" sortable />
                </el-table>
              </el-card>
            </el-col>
            <el-col :span="8">
              <el-card class="ps-card audit-mini">
                <template #header><span class="ps-card-title">Top 操作用户</span></template>
                <el-table :data="overview.topUsers" size="small" empty-text="暂无数据">
                  <el-table-column prop="user" label="用户" show-overflow-tooltip />
                  <el-table-column prop="count" label="操作数" width="100" sortable />
                </el-table>
              </el-card>
            </el-col>
            <el-col :span="8">
              <el-card class="ps-card audit-mini">
                <template #header><span class="ps-card-title">Top 被操作文档</span></template>
                <el-table :data="overview.topDocs" size="small" empty-text="暂无数据">
                  <el-table-column prop="doc" label="文档" show-overflow-tooltip />
                  <el-table-column prop="count" label="次数" width="80" sortable />
                </el-table>
              </el-card>
            </el-col>
          </el-row>
        </div>
      </el-tab-pane>

      <el-tab-pane name="heat">
        <template #label>
          <span class="ps-tab-label">访问热度
            <el-tag size="small" round class="ps-tab-badge">{{ heat.distinctDocs }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <div class="ps-stat-grid">
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><View /></el-icon></div>
              <div><div class="ps-stat-value">{{ heat.totalViews }}</div><div class="ps-stat-label">总访问次数</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><User /></el-icon></div>
              <div><div class="ps-stat-value">{{ heat.distinctUsers }}</div><div class="ps-stat-label">访问人数</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon green"><el-icon><Files /></el-icon></div>
              <div><div class="ps-stat-value">{{ heat.distinctDocs }}</div><div class="ps-stat-label">涉及文档</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><Timer /></el-icon></div>
              <div><div class="ps-stat-value">{{ windowMinutes / 60 }}<small> 小时窗口</small></div><div class="ps-stat-label">统计时间窗</div></div></div>
          </div>
          <el-row :gutter="16">
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header>
                  <div class="ps-card-head">
                    <span class="ps-card-title">Top10 热门文档</span>
                    <el-input v-model="heatDocKeyword" size="small" clearable placeholder="筛选文档" style="width:160px;margin-left:auto" />
                  </div>
                </template>
                <el-table :data="heatDocs" size="small" empty-text="暂无 View 数据（需开启 View 审计并采集）">
                  <el-table-column prop="doc" label="文档" show-overflow-tooltip />
                  <el-table-column prop="views" label="访问次数" width="100" sortable />
                  <el-table-column prop="users" label="访问人数" width="90" />
                </el-table>
              </el-card>
            </el-col>
            <el-col :span="12">
              <el-card class="ps-card">
                <template #header>
                  <div class="ps-card-head">
                    <span class="ps-card-title">Top10 活跃用户</span>
                    <el-input v-model="heatUserKeyword" size="small" clearable placeholder="筛选用户" style="width:160px;margin-left:auto" />
                  </div>
                </template>
                <el-table :data="heatUsers" size="small" empty-text="暂无 View 数据">
                  <el-table-column prop="user" label="用户" show-overflow-tooltip />
                  <el-table-column prop="views" label="访问次数" width="100" sortable />
                  <el-table-column prop="docs" label="涉及文档" width="90" />
                </el-table>
              </el-card>
            </el-col>
          </el-row>
        </div>
      </el-tab-pane>

      <el-tab-pane name="detail">
        <template #label>
          <span class="ps-tab-label">操作明细
            <el-tag v-if="total" size="small" round class="ps-tab-badge">{{ total }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-input v-model="filters.user" placeholder="用户" clearable class="ps-search" style="width:180px" @keyup.enter="search" @clear="search" />
              <el-input v-model="filters.category" placeholder="动作类别" clearable style="width:150px" @keyup.enter="search" @clear="search" />
              <el-input v-model="filters.doc" placeholder="文档路径" clearable style="width:220px" @keyup.enter="search" @clear="search" />
              <div class="ps-toolbar-right">
                <el-button type="primary" @click="search">查询</el-button>
              </div>
            </div>
            <el-table :data="items" v-loading="loading" size="small" empty-text="暂无审计数据（需在站点集开启审计并由 Archive.Agent 采集）">
              <el-table-column label="时间" width="170"><template #default="{ row }">{{ fmt(row.occurredUtc) }}</template></el-table-column>
              <el-table-column prop="userLogin" label="用户" width="180" show-overflow-tooltip />
              <el-table-column label="动作" width="120">
                <template #default="{ row }"><el-tag size="small" :type="catTag(row.actionCategory)">{{ row.actionCategory || row.eventType }}</el-tag></template>
              </el-table-column>
              <el-table-column prop="eventType" label="事件类型" width="120" />
              <el-table-column prop="itemType" label="对象" width="100" />
              <el-table-column prop="docLocation" label="文档/位置" min-width="260" show-overflow-tooltip />
            </el-table>
            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next, jumper" :total="total"
                :page-size="pageSize" :current-page="page" :page-sizes="[20, 50, 100, 200]"
                @current-change="onPage" @size-change="onSize" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
<style scoped>
/* 概览页签：三张小表各有数据后整页会超过一屏（实测 993/890）→ 表格内部滚动，
   统计卡与页签保持在首屏内。注意 el-table 内部 DOM 属子组件，必须 :deep()。 */
.audit-mini :deep(.el-table .el-table__body-wrapper) { max-height: calc(100vh - 700px); overflow-y: auto; }
</style>
