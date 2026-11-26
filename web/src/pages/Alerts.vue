<script setup lang="ts">
import { ref, computed, onMounted, reactive } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { fetchAlerts, ackAlert, closeAlert, fetchAlertSla } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { useUserStore } from '@/store/user'
import { fmtShort as fmtTime } from '@/utils/time'

const loading = ref(false)
const items = ref<any[]>([])
const total = ref(0)
const sla = ref<any>(null)
const filter = reactive({ level: '', status: '', objectType: '', keyword: '', page: 1, pageSize: 50 })

// 与后端授权一致：Viewer 只读（后端已强制，前端同步禁用按钮，避免点了才弹 403）
const user = useUserStore()
const canHandle = computed(() => user.role !== 'Viewer')

// —— 页签（2026-09-22：预警列表 / 处理 SLA）
const tab = ref('list')
const openCount = computed(() => items.value.filter((a: any) => a.status !== 'Closed' && a.status !== 'Resolved').length)

async function load() {
  loading.value = true
  try {
    const data = await fetchAlerts(filter)
    items.value = data.items
    total.value = data.total
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
async function loadSla() {
  try { sla.value = await fetchAlertSla(30) } catch { /* 忽略 */ }
}
function fmtMin(v: number | null | undefined) { return v == null ? '—' : (v < 60 ? v + ' 分钟' : (v / 60).toFixed(1) + ' 小时') }
function statusLabel(v?: string) { return ({ Open: '未处理', Acknowledged: '已确认', Closed: '已关闭', Resolved: '已恢复' } as any)[v || ''] || v || '-' }

function search() { filter.page = 1; load() }

async function ack(row: any) {
  let value: string
  try { ({ value } = await ElMessageBox.prompt('确认备注', '确认预警', { inputPlaceholder: '已通知相关人员处理...' })) }
  catch { return } // 用户取消
  try {
    await ackAlert(row.id, value || '已确认')
    ElMessage.success('已确认')
    load()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '确认失败') }
}

async function close(row: any) {
  let value: string
  try { ({ value } = await ElMessageBox.prompt('关闭原因', '关闭预警', { inputPlaceholder: '指标已恢复 / 完成治理' })) }
  catch { return } // 用户取消
  try {
    await closeAlert(row.id, value || '已恢复')
    ElMessage.success('已关闭')
    load()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '关闭失败') }
}

function levelType(l: string) { return l === 'Red' ? 'danger' : l === 'Yellow' ? 'warning' : 'info' }

onMounted(() => { load(); loadSla() })
</script>

<template>
  <PageShell title="预警中心" icon="Bell" sub="确认 / 关闭 / 自动恢复 / 邮件通知；列表支持按等级、状态、对象类型与关键字筛选并分页">
    <template #actions>
      <el-tag v-if="!canHandle" type="info" size="small">当前角色只读（Viewer 不能确认/关闭）</el-tag>
      <el-button size="small" @click="load(); loadSla()">刷新</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs">
      <el-tab-pane name="list">
        <template #label>
          <span class="ps-tab-label">预警列表
            <el-tag v-if="openCount > 0" size="small" round type="warning" class="ps-tab-badge">{{ openCount }} 未闭环</el-tag>
            <el-tag v-else size="small" round class="ps-tab-badge">{{ total }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
          <el-card class="ps-card">
            <div class="ps-toolbar">
              <el-select v-model="filter.level" placeholder="等级" clearable style="width:120px" @change="search">
                <el-option label="红色" value="Red" /><el-option label="黄色" value="Yellow" />
              </el-select>
              <el-select v-model="filter.status" placeholder="状态" clearable style="width:140px" @change="search">
                <el-option label="Open" value="Open" /><el-option label="Acknowledged" value="Acknowledged" />
                <el-option label="Closed" value="Closed" /><el-option label="Resolved" value="Resolved" />
              </el-select>
              <el-select v-model="filter.objectType" placeholder="对象类型" clearable style="width:140px" @change="search">
                <el-option label="Site" value="Site" /><el-option label="DB" value="DB" /><el-option label="Server" value="Server" />
                <el-option label="Archive" value="Archive" />
              </el-select>
              <el-input v-model="filter.keyword" placeholder="按对象名搜索" clearable class="ps-search" @keyup.enter="search" @clear="search" />
              <div class="ps-toolbar-right"><el-button type="primary" @click="search">查询</el-button></div>
            </div>

            <el-table :data="items" v-loading="loading">
              <el-table-column label="等级" width="100">
                <template #default="{ row }"><el-tag :type="levelType(row.alertLevel)">{{ row.alertLevel }}</el-tag></template>
              </el-table-column>
              <!-- 列宽按现场真实数据定：规则最长 18 字符（"Site Collection 容量"），对象列要放下 16 字符主机名
                   （WIN-BTK47LMFDFJ / DESKTOP-U7I3LN3）；摘要与对象都是长文本，靠 tooltip 展示 -->
              <el-table-column prop="ruleName" label="规则" width="188" show-overflow-tooltip />
              <el-table-column prop="objectName" label="对象" width="180" show-overflow-tooltip />
              <el-table-column prop="summary" label="摘要" min-width="150" show-overflow-tooltip />
              <el-table-column prop="currentValue" label="当前值" width="178" show-overflow-tooltip />
              <el-table-column prop="thresholdValue" label="阈值" width="90" />
              <el-table-column label="状态" width="105">
                <template #default="{ row }">{{ statusLabel(row.status) }}</template>
              </el-table-column>
              <el-table-column label="最近触发" width="130">
                <template #default="{ row }">
                  <el-tooltip :content="row.lastTriggeredAt || '-'" placement="top"><span>{{ fmtTime(row.lastTriggeredAt) }}</span></el-tooltip>
                </template>
              </el-table-column>
              <el-table-column label="操作" width="170" fixed="right">
                <template #default="{ row }">
                  <el-tooltip placement="top" content="标记“已有人在处理”，记录确认时间与备注（用于 MTTA 统计）。不代表问题已解决，预警仍活跃。">
                    <el-button size="small" type="primary" @click="ack(row)" :disabled="row.status==='Closed' || !canHandle">确认</el-button>
                  </el-tooltip>
                  <el-tooltip placement="top" content="人工标记此预警已处理完毕。指标恢复时系统也会自动转为“已恢复”。">
                    <el-button size="small" type="danger" @click="close(row)" :disabled="row.status==='Closed' || !canHandle">关闭</el-button>
                  </el-tooltip>
                </template>
              </el-table-column>
            </el-table>

            <div class="ps-pager">
              <el-pagination background layout="total, sizes, prev, pager, next, jumper" :total="total"
                v-model:current-page="filter.page" v-model:page-size="filter.pageSize"
                :page-sizes="[20, 50, 100, 200]" @change="load" />
            </div>
          </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="sla">
        <template #label><span class="ps-tab-label">处理 SLA</span></template>
        <div class="ps-pane">
          <el-alert type="info" :closable="false" show-icon>
            <template #title><b>预警怎么处理？</b>（确认 / 关闭 / 自动恢复 / 邮件）</template>
            <div style="font-size:13px;line-height:1.9">
              <div>🔹 <b>确认</b>：值班人点一下 = “我看到了，我来处理”。系统记下<b>确认时间</b>（用于统计平均响应时长 MTTA）和备注，并让同事知道已有人接手。<b>注意：确认 ≠ 问题已解决</b>，预警仍算活跃、灯还亮着。</div>
              <div>🔹 <b>关闭</b>：人工标记此预警已处理完毕（如已完成治理）。</div>
              <div>🔹 <b>自动恢复</b>：当指标回落正常，系统会<b>自动</b>把预警转为“已恢复”，无需手动关闭。</div>
              <div>🔹 <b>邮件通知</b>：开启 SMTP 后（默认关闭），新预警与恢复会按收件人等级自动发邮件。</div>
            </div>
          </el-alert>

          <div v-if="sla" class="ps-stat-grid">
            <div class="ps-stat-card"><div class="ps-stat-icon blue"><el-icon><Bell /></el-icon></div>
              <div><div class="ps-stat-value">{{ sla.totalEvents }}</div><div class="ps-stat-label">近 30 天预警事件</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon green"><el-icon><CircleCheck /></el-icon></div>
              <div><div class="ps-stat-value">{{ sla.acknowledged }}</div><div class="ps-stat-label">已确认</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon indigo"><el-icon><Select /></el-icon></div>
              <div><div class="ps-stat-value">{{ sla.resolved }}</div><div class="ps-stat-label">已恢复 / 关闭</div></div></div>
            <div class="ps-stat-card"><div class="ps-stat-icon orange"><el-icon><Timer /></el-icon></div>
              <div>
                <div class="ps-stat-value">{{ fmtMin(sla.mttaMinutes) }}<small v-if="sla.acknowledged > 0"> P90 {{ fmtMin(sla.mttaP90Minutes) }}</small></div>
                <div class="ps-stat-label">MTTA 平均确认<small v-if="sla.acknowledged === 0" style="color:#909399"> · 窗口内暂无确认记录</small></div>
              </div></div>
          </div>
          <el-card v-if="sla" class="ps-card">
            <template #header>
              <div class="ps-card-head">
                <span class="ps-card-title">恢复时长</span>
                <span class="ps-card-sub">MTTR 平均恢复 {{ fmtMin(sla.mttrMinutes) }} · P90 {{ fmtMin(sla.mttrP90Minutes) }}</span>
              </div>
            </template>
            <el-progress :percentage="sla.totalEvents ? Math.round((sla.resolved / sla.totalEvents) * 100) : 0" :stroke-width="18" status="success" />
            <div class="ps-card-sub" style="margin-top:8px">闭环率 = 已恢复·已关闭 / 预警事件（近 30 天）</div>
          </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>
