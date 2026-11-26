<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import * as echarts from 'echarts'
import { ElMessage } from 'element-plus'
import client from '@/api/client'
import { fetchAgents } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'

type ProcessRow = { processId: number; startUtcTicks: string; name: string; cpuPercent: number | null;
  privateBytes: number; workingSetBytes: number; privateGrowthBytes: number; candidateMode?: string }
const servers = ref<any[]>([]), serverId = ref<number>(), latest = ref<any>(null)
const busy = ref(false), error = ref(''), keyword = ref(''), sort = ref('cpu'), tab = ref('live')
const rowsPage = ref(1), resultPage = ref(1), results = ref<any>({ items: [], total: 0 }), requests = ref<any[]>([])
const selected = ref<ProcessRow>(), history = ref<any[]>([]), historyEl = ref<HTMLElement>()
const detail = ref<any>(null), detailOpen = ref(false), detailBusy = ref(false), capturing = ref(false)
const mode = ref('Auto'), stackKind = ref('Cpu')
let timer: ReturnType<typeof setTimeout> | undefined, stopped = false, controller: AbortController | undefined
let chart: echarts.ECharts | undefined, resizeObserver: ResizeObserver | undefined, generation = 0
const mib = (n: number | null | undefined) => n == null ? '—' : (n / 1048576).toFixed(1)
const stale = computed(() => !latest.value || latest.value.stale)
const filtered = computed(() => {
  const text = keyword.value.trim().toLowerCase()
  const rows: ProcessRow[] = [...(latest.value?.snapshot?.items ?? [])]
  return rows.filter(x => !text || `${x.name} ${x.processId}`.toLowerCase().includes(text)).sort((a, b) =>
    sort.value === 'memory' ? b.privateBytes - a.privateBytes : sort.value === 'workingSet' ? b.workingSetBytes - a.workingSetBytes :
      sort.value === 'growth' ? b.privateGrowthBytes - a.privateGrowthBytes : (b.cpuPercent ?? -1) - (a.cpuPercent ?? -1))
})
const paged = computed(() => filtered.value.slice((rowsPage.value - 1) * 15, rowsPage.value * 15))
const evidence = computed(() => detail.value?.result?.evidence)
const stacks = computed(() => (evidence.value?.stacks ?? []).filter((x: any) => x.kind === stackKind.value))
const qualityWarning = computed(() => {
  const r = detail.value?.result, e = evidence.value
  return e && (!e.rundownComplete || e.droppedEvents || e.malformedEvents || e.methodMapLimited || e.stackTableLimited ||
    r.kernelEventsLost || r.clrEventsLost || r.realTimeBuffersLost)
})
function status(value: string) {
  return ({ Idle: '等待持续高占用', Capturing: '正在短时采样', Completed: '采样结束', Queued: '等待 Agent', Running: '采样中', Expired: '请求已过期',
    Skipped: '已跳过', Aborted: '采样中断', Unavailable: '暂不可用', HelperMissing: '诊断组件未部署', CleanupUnavailable: '诊断组件或清理不可用',
    HourlyCaptureCount: '本小时次数已用完', HourlyCaptureSeconds: '本小时采样时长已用完', ProcessCooldown: '进程冷却中',
    SpoolFull: '结果队列已满', AgentResourcePressure: '资源保护暂停', ModuleDisabled: '诊断模块关闭', BudgetUnavailable: '预算记录不可用' } as Record<string, string>)[value] ?? value
}
async function refresh() {
  if (busy.value || !serverId.value || stopped || document.hidden) return
  busy.value = true
  const node = serverId.value, revision = generation
  controller = new AbortController()
  try {
    const params = { serverId: node }, config = { params, signal: controller.signal }
    const [live, captures, queued] = await Promise.all([
      client.get('/api/process-activity/latest', config),
      client.get('/api/process-activity/results', { ...config, params: { ...params, page: resultPage.value } }),
      client.get('/api/process-activity/requests', config)
    ])
    if (revision !== generation || stopped) return
    latest.value = live.data; results.value = captures.data; requests.value = queued.data; error.value = ''
  } catch (ex: any) {
    if (ex.code !== 'ERR_CANCELED' && revision === generation) {
      error.value = ex.response?.data?.message || '读取失败；当前内容可能已过期'
      if (latest.value) latest.value = { ...latest.value, stale: true }
    }
  } finally { busy.value = false }
}
async function poll() {
  await refresh()
  if (!stopped) timer = setTimeout(poll, 5000)
}
async function selectProcess(row: ProcessRow) {
  selected.value = row; history.value = []
  const revision = generation
  try {
    const { data } = await client.get('/api/process-activity/history', { params: {
      serverId: serverId.value, processId: row.processId, startUtcTicks: row.startUtcTicks, minutes: 60
    } })
    if (stopped || revision !== generation || selected.value !== row) return
    history.value = data
    await nextTick(); drawHistory()
  } catch { /* global API toast supplies the error */ }
}
function drawHistory() {
  if (!historyEl.value) return
  chart ??= echarts.init(historyEl.value)
  chart.setOption({ tooltip: { trigger: 'axis' }, legend: { data: ['CPU %', '私有内存 MiB'] },
    grid: { left: 55, right: 65, bottom: 45, top: 40 },
    xAxis: { type: 'category', data: history.value.map(x => fmtDateTime(x.observedUtc)), axisLabel: { formatter: (x: string) => x.slice(-8) } },
    yAxis: [{ type: 'value', min: 0, max: 100, name: 'CPU %' }, { type: 'value', name: 'MiB', scale: true }],
    series: [{ name: 'CPU %', type: 'line', connectNulls: false, data: history.value.map(x => x.process?.cpuPercent ?? null) },
      { name: '私有内存 MiB', type: 'line', yAxisIndex: 1, connectNulls: false, data: history.value.map(x => x.process ? +(x.process.privateBytes / 1048576).toFixed(1) : null) }] })
  resizeObserver ??= new ResizeObserver(() => chart?.resize())
  resizeObserver.observe(historyEl.value)
}
async function capture(row: ProcessRow) {
  capturing.value = true
  try {
    await client.post('/api/process-activity/requests', { serverId: serverId.value, processId: row.processId, startUtcTicks: row.startUtcTicks, mode: mode.value })
    ElMessage.success('已提交短时采样，Agent 将校验进程身份和资源预算'); await refresh()
  } catch (ex: any) { ElMessage.error(ex.response?.data?.message || '提交失败') }
  finally { capturing.value = false }
}
async function openResult(id: string) {
  detail.value = null; detailOpen.value = true; detailBusy.value = true
  const revision = generation
  try {
    const { data } = await client.get(`/api/process-activity/results/${id}`)
    if (!stopped && revision === generation) { detail.value = data; stackKind.value = data.mode === 'Memory' ? 'Allocation' : 'Cpu' }
  } finally { detailBusy.value = false }
}
watch([keyword, sort], () => { rowsPage.value = 1 })
watch(resultPage, refresh)
watch(serverId, () => {
  generation++; controller?.abort(); latest.value = null; results.value = { items: [], total: 0 }; requests.value = []
  selected.value = undefined; history.value = []; detailOpen.value = false; resultPage.value = 1; rowsPage.value = 1
  chart?.dispose(); chart = undefined; resizeObserver?.disconnect(); refresh()
})
function visibilityChanged() { if (!document.hidden) refresh() }
onMounted(async () => {
  document.addEventListener('visibilitychange', visibilityChanged)
  try {
    const data = await fetchAgents()
    if (stopped) return
    servers.value = (data.items ?? []).filter((x: any) => x.agentId)
    serverId.value = (servers.value.find((x: any) => x.serverRole === 'WFE') ?? servers.value[0])?.id
    await nextTick()
    await poll()
  } catch { error.value = '无法读取服务器列表' }
})
onUnmounted(() => { stopped = true; generation++; clearTimeout(timer); controller?.abort(); document.removeEventListener('visibilitychange', visibilityChanged); resizeObserver?.disconnect(); chart?.dispose() })
</script>

<template>
  <PageShell title="进程活动" icon="Cpu" sub="持续观察 CPU 与内存增长，在短时采样窗口内定位热点方法和调用链。">
    <template #actions>
      <el-select v-model="serverId" filterable placeholder="选择服务器" style="width: 260px" aria-label="服务器">
        <el-option v-for="node in servers" :key="node.id" :label="node.serverName" :value="node.id" />
      </el-select>
      <el-button :loading="busy" @click="refresh">刷新</el-button>
    </template>
    <el-alert v-if="error" :title="error" type="error" :closable="false" show-icon />
    <div class="activity-status">
      <el-tag :type="stale ? 'warning' : 'success'">{{ stale ? '无实时数据 / 数据已过期' : '数据新鲜' }}</el-tag>
      <span>最近采样：{{ latest?.observedUtc ? fmtDateTime(latest.observedUtc) : '暂无' }}</span>
      <span v-if="latest?.snapshot">{{ status(latest.snapshot.state) }} · 扫描 {{ latest.snapshot.totalProcesses }} 个进程 · 无法读取 {{ latest.snapshot.inaccessibleProcesses }} 个</span>
    </div>
    <el-alert v-if="latest?.snapshot?.coverageLimited" title="进程数量或展示上限已达到，覆盖不完整。" type="warning" :closable="false" />
    <el-tabs v-model="tab" class="ps-tabs">
      <el-tab-pane label="当前进程" name="live">
        <div class="activity-toolbar">
          <el-input v-model="keyword" clearable placeholder="搜索进程名 / PID" style="width: 240px" />
          <el-select v-model="sort" aria-label="排序" style="width: 170px"><el-option label="按 CPU" value="cpu" /><el-option label="按私有内存" value="memory" /><el-option label="按工作集" value="workingSet" /><el-option label="按内存增量" value="growth" /></el-select>
          <el-select v-model="mode" aria-label="采样类型" style="width: 170px"><el-option label="CPU 和分配" value="Auto" /><el-option label="CPU 调用栈" value="Cpu" /><el-option label="内存分配" value="Memory" /></el-select>
          <span>每 5 秒刷新；切到后台暂停页面请求</span>
        </div>
        <p class="activity-note">列表合并 CPU、私有内存、工作集和增长量的前列进程。工作集反映当前驻留内存，可能包含共享页。CPU 按整机逻辑核数归一化；内存增量是相邻采样差值。首个 CPU 样本显示“—”。</p>
        <el-table :data="paged" stripe max-height="540" empty-text="暂无进程观测；请检查 Agent 的 ProcessMonitoring 模块">
          <el-table-column prop="name" label="进程" min-width="180" />
          <el-table-column prop="processId" label="PID" width="90" />
          <el-table-column label="CPU %" width="100"><template #default="{ row }">{{ row.cpuPercent == null ? '—' : row.cpuPercent.toFixed(1) }}</template></el-table-column>
          <el-table-column label="私有内存 MiB" width="140"><template #default="{ row }">{{ mib(row.privateBytes) }}</template></el-table-column>
          <el-table-column label="工作集 MiB" width="130"><template #default="{ row }">{{ mib(row.workingSetBytes) }}</template></el-table-column>
          <el-table-column label="内存增量 MiB" width="140"><template #default="{ row }">{{ mib(row.privateGrowthBytes) }}</template></el-table-column>
          <el-table-column label="持续压力" width="120"><template #default="{ row }">{{ row.candidateMode || '—' }}</template></el-table-column>
          <el-table-column label="操作" width="210" fixed="right"><template #default="{ row }">
            <el-button link type="primary" @click="selectProcess(row)">趋势</el-button>
            <el-button link type="primary" :disabled="stale || !latest?.canRequest || latest?.snapshot?.state === 'ModuleDisabled' || capturing" @click="capture(row)">短时采样</el-button>
          </template></el-table-column>
        </el-table>
        <el-pagination v-model:current-page="rowsPage" :page-size="15" :total="filtered.length" layout="total, prev, pager, next" />
        <p v-if="!latest?.canRequest" class="activity-note">手工采样需要中心授权的 Windows 账号或组。采样仍受 Agent 的本地开关、冷却和资源预算限制。</p>
        <section v-if="selected" class="activity-history">
          <h3>{{ selected.name }}（{{ selected.processId }}）最近一小时</h3>
          <div ref="historyEl" style="height: 260px" role="img" aria-label="进程 CPU 和私有内存趋势" />
          <p class="activity-note">每分钟保留一份观测；不在当时前列名单中的进程显示缺口，不填成零。当前趋势在点击时读取。</p>
        </section>
      </el-tab-pane>
      <el-tab-pane label="诊断记录" name="results">
        <p class="activity-note">结果描述采样窗口内的执行与分配热点。分配热点不能单独证明内存泄漏或对象为什么仍被引用。</p>
        <el-table :data="results.items" stripe empty-text="暂无诊断记录">
          <el-table-column label="开始时间" min-width="180"><template #default="{ row }">{{ fmtDateTime(row.startedUtc) }}</template></el-table-column>
          <el-table-column prop="processId" label="PID" width="100" /><el-table-column prop="mode" label="类型" width="110" />
          <el-table-column label="结果" min-width="160"><template #default="{ row }">{{ status(row.status) }}</template></el-table-column>
          <el-table-column label="操作" width="150"><template #default="{ row }"><el-button link type="primary" @click="openResult(row.sessionId)">查看调用链</el-button></template></el-table-column>
        </el-table>
        <el-pagination v-model:current-page="resultPage" :page-size="20" :total="results.total" layout="total, prev, pager, next" />
        <h3>最近一小时的手工请求</h3>
        <el-table :data="requests" size="small" empty-text="暂无手工请求"><el-table-column prop="processId" label="PID" /><el-table-column prop="mode" label="类型" /><el-table-column label="状态"><template #default="{ row }">{{ status(row.status) }}</template></el-table-column></el-table>
      </el-tab-pane>
    </el-tabs>
    <el-drawer v-model="detailOpen" title="短时采样证据" size="75%">
      <div v-loading="detailBusy">
        <template v-if="detail">
          <p>PID {{ detail.processId }} · {{ fmtDateTime(detail.startedUtc) }} · {{ status(detail.result?.status) }}</p>
          <el-alert v-if="!evidence" :title="detail.result?.reason || detail.result?.error || '本次没有取得调用栈证据'" type="warning" :closable="false" />
          <template v-else>
            <el-alert :title="qualityWarning ? '本次证据存在丢失、截断或方法映射不完整，请结合下方覆盖率判断。' : '以下为采样热点；未解析的帧保留地址，不推测方法名。'" :type="qualityWarning ? 'warning' : 'info'" :closable="false" />
            <div class="activity-quality">
              <span>CPU 样本 {{ evidence.cpuSamples }} / 含托管方法 {{ evidence.cpuSamplesWithManagedMethod }}</span>
              <span>分配样本 {{ evidence.allocationSamples }} / 含托管方法 {{ evidence.allocationSamplesWithManagedMethod }}</span>
              <span>自然 GC 完成 {{ evidence.gcCompleted }} 次</span>
              <span>ETW 丢失 {{ (detail.result.kernelEventsLost || 0) + (detail.result.clrEventsLost || 0) }} · 消费丢失 {{ evidence.droppedEvents }} · 解码失败 {{ evidence.malformedEvents }}</span>
            </div>
            <el-radio-group v-model="stackKind"><el-radio-button value="Cpu">CPU 热点调用链</el-radio-button><el-radio-button value="Allocation">内存分配调用链</el-radio-button></el-radio-group>
            <p class="activity-note">展开查看模块、方法和签名。分配类型是抽样对象类型，不能把整个分配周期的字节数归给该类型。</p>
            <el-table :data="stacks" empty-text="本次窗口没有该类可用样本">
              <el-table-column type="expand"><template #default="{ row }"><ol class="activity-frames"><li v-for="(frame, i) in row.frames" :key="i"><code>{{ frame.method || `未解析 ${frame.address}` }}</code><span v-if="frame.module"> · {{ frame.module }}</span><small v-if="frame.signature">{{ frame.signature }}</small></li></ol></template></el-table-column>
              <el-table-column label="热点方法 / 首个可解析帧" min-width="250"><template #default="{ row }"><code>{{ row.frames.find((f: any) => f.method)?.method || '暂无可解析方法，请展开查看地址' }}</code></template></el-table-column>
              <el-table-column prop="count" label="样本数" width="100" />
              <el-table-column label="占该类样本" width="130"><template #default="{ row }">{{ ((row.count / Math.max(1, stackKind === 'Cpu' ? evidence.cpuSamples : evidence.allocationSamples)) * 100).toFixed(1) }}%</template></el-table-column>
              <el-table-column v-if="stackKind === 'Allocation'" prop="sampledType" label="抽样对象类型" min-width="200" />
            </el-table>
            <p class="activity-note">未使用 DMP、堆遍历或强制 GC。原生代码及部分预编译方法可能需要匹配符号才能解析；这里不据此断言泄漏根因。</p>
          </template>
        </template>
      </div>
    </el-drawer>
  </PageShell>
</template>

<style scoped>
.activity-status, .activity-toolbar, .activity-quality { display:flex; flex-wrap:wrap; align-items:center; gap:14px; margin:14px 0; }
.activity-note { color:#606266; font-size:13px; line-height:1.7; }
.activity-history { padding-top:16px; }
.activity-frames { padding:12px 32px; line-height:1.8; overflow-wrap:anywhere; }
.activity-frames small { display:block; color:#6b7280; }
code { overflow-wrap:anywhere; }
.el-pagination { margin-top:16px; }
</style>
