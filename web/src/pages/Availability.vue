<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  createProbeTarget, deleteProbeTarget, fetchClientTimings, fetchProbeResults,
  fetchProbeTargets, recordClientTiming, runProbeTarget, updateProbeTarget
} from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'

const loading = ref(false)
const targets = ref<any[]>([])
const results = ref<any>({ summary: [], items: [] })
const clientTimings = ref<any[]>([])
const withinHours = ref(24)
const editVisible = ref(false)
const editingId = ref<number | null>(null)
const probingId = ref<number | null>(null)
const browserProbingId = ref<number | null>(null)
const form = reactive<any>({
  name: '', url: 'http://192.0.2.4/', probeKind: 'Home',
  expectedStatusMin: 200, expectedStatusMax: 399,
  timeoutSeconds: 20, intervalMinutes: 5, enabled: true, notes: ''
})

async function load() {
  loading.value = true
  try {
    const [targetData, resultData, clientData] = await Promise.all([
      fetchProbeTargets(), fetchProbeResults({ withinHours: withinHours.value }),
      fetchClientTimings({ withinHours: withinHours.value })
    ])
    targets.value = targetData.items ?? []
    results.value = resultData
    clientTimings.value = clientData.items ?? []
  } finally { loading.value = false }
}

function openCreate() {
  editingId.value = null
  Object.assign(form, {
    name: '', url: 'http://192.0.2.4/', probeKind: 'Home',
    expectedStatusMin: 200, expectedStatusMax: 399,
    timeoutSeconds: 20, intervalMinutes: 5, enabled: true, notes: ''
  })
  editVisible.value = true
}

function openEdit(row: any) {
  editingId.value = row.id
  Object.assign(form, row)
  editVisible.value = true
}

async function save() {
  try {
    if (editingId.value) await updateProbeTarget(editingId.value, { ...form })
    else await createProbeTarget({ ...form })
    editVisible.value = false
    ElMessage.success('探针目标已保存')
    await load()
  } catch (e: any) {
    ElMessage.error(e.response?.data?.message || '保存失败')
  }
}

async function remove(row: any) {
  await ElMessageBox.confirm(`删除探针「${row.name}」及其历史结果？`, '删除确认', { type: 'warning' })
  await deleteProbeTarget(row.id)
  await load()
}

async function run(row: any) {
  probingId.value = row.id
  try {
    const result = await runProbeTarget(row.id)
    ElMessage[result.success ? 'success' : 'warning'](
      result.success ? `探测成功：TTFB ${result.ttfbMs} ms` : `探测失败：${result.errorMessage}`)
    await load()
  } finally { probingId.value = null }
}

/**
 * 真实浏览器观测：no-cors fetch 计 TTFB/下载，隐藏 iframe 的 load 计时页面上屏。
 * 由于跨域，不读取页面内容、DOM 或业务数据。
 */
async function browserProbe(row: any) {
  browserProbingId.value = row.id
  const iframe = document.createElement('iframe')
  iframe.style.cssText = 'position:fixed;width:1px;height:1px;left:-9999px;top:-9999px;opacity:0'
  iframe.setAttribute('aria-hidden', 'true')
  document.body.appendChild(iframe)
  let loadMs: number | null = null
  let stableMs: number | null = null
  let ttfbMs: number | null = null
  let downloadMs: number | null = null
  let success = false
  let errorMessage: string | null = null
  try {
    const fetchStart = performance.now()
    const response = await fetch(row.url, { mode: 'no-cors', cache: 'no-store' })
    ttfbMs = Math.round(performance.now() - fetchStart)
    const body = await response.blob().catch(() => null)
    downloadMs = Math.round(performance.now() - fetchStart)
    if (body && body.size > 2 * 1024 * 1024) errorMessage = '页面响应超过 2MB，仅记录已观测时间'

    const navStart = performance.now()
    await new Promise<void>((resolve, reject) => {
      const timeout = window.setTimeout(() => reject(new Error('页面加载超过 20 秒')), 20000)
      iframe.onload = () => { window.clearTimeout(timeout); resolve() }
      iframe.onerror = () => { window.clearTimeout(timeout); reject(new Error('iframe 加载失败')) }
      iframe.src = `${row.url}${row.url.includes('?') ? '&' : '?'}_spm_probe=${Date.now()}`
    })
    loadMs = Math.round(performance.now() - navStart)
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())))
    stableMs = Math.round(performance.now() - navStart)
    success = true
  } catch (e: any) {
    errorMessage = String(e.message || e)
  } finally {
    iframe.remove()
  }
  await recordClientTiming({
    targetUrl: row.url,
    pageName: row.name,
    recordedAtUtc: new Date().toISOString(),
    browser: navigator.userAgent.includes('Edg/') ? 'Edge' : navigator.userAgent.includes('Chrome/') ? 'Chrome' : 'Browser',
    deviceType: matchMedia('(max-width: 800px)').matches ? 'Mobile' : 'Desktop',
    ttfbMs, downloadMs, loadMs, stableMs, success, errorMessage,
    userAgent: navigator.userAgent
  }).catch(() => {})
  ElMessage[success ? 'success' : 'warning'](success ? `浏览器探针完成：load ${loadMs} ms` : `浏览器探针失败：${errorMessage}`)
  browserProbingId.value = null
  await load()
}

function fmtMs(v: any) { return v == null ? '—' : `${v} ms` }
function fmtRate(v: any) { return v == null ? '—' : `${v}%` }

onMounted(load)
</script>

<template>
  <PageShell title="可用性与客户端体验" icon="Connection"
    sub="外部只读合成事务探针（DNS/TCP/TLS/TTFB/下载）与真实浏览器 load/stable 时间">
    <template #actions>
      <el-select v-model="withinHours" size="small" style="width:130px" @change="load">
        <el-option :value="24" label="近 24 小时" />
        <el-option :value="168" label="近 7 天" />
        <el-option :value="720" label="近 30 天" />
      </el-select>
      <el-button size="small" type="primary" @click="openCreate">新增探针</el-button>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <div v-loading="loading">
      <el-alert type="info" :closable="false" show-icon style="margin-bottom:14px"
        title="探针只读取少量响应字节以测 TTFB/下载，不解析也不保存页面内容；浏览器观测默认只上报计时数字。" />

      <el-card class="ps-card">
        <template #header><span class="ps-card-title">探针目标</span></template>
        <el-table :data="targets" size="small" empty-text="暂无探针目标">
          <el-table-column prop="name" label="名称" min-width="160" />
          <el-table-column prop="url" label="URL" min-width="280" show-overflow-tooltip />
          <el-table-column prop="probeKind" label="类型" width="90" />
          <el-table-column label="状态" width="90">
            <template #default="{ row }"><el-tag size="small" :type="row.enabled ? 'success' : 'info'">{{ row.enabled ? '启用' : '停用' }}</el-tag></template>
          </el-table-column>
          <el-table-column prop="intervalMinutes" label="间隔分钟" width="95" />
          <el-table-column label="操作" width="300" fixed="right">
            <template #default="{ row }">
              <el-button link size="small" :loading="probingId === row.id" @click="run(row)">立即探测</el-button>
              <el-button link size="small" :loading="browserProbingId === row.id" @click="browserProbe(row)">浏览器测量</el-button>
              <el-button link size="small" @click="openEdit(row)">编辑</el-button>
              <el-button link size="small" type="danger" @click="remove(row)">删除</el-button>
            </template>
          </el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><span class="ps-card-title">探针汇总</span></template>
        <el-table :data="results.summary" size="small" empty-text="暂无探针结果">
          <el-table-column prop="targetName" label="目标" min-width="170" />
          <el-table-column prop="checks" label="检查次数" width="95" />
          <el-table-column label="成功率" width="100"><template #default="{ row }">{{ fmtRate(row.successRate) }}</template></el-table-column>
          <el-table-column prop="failures" label="失败" width="80" />
          <el-table-column label="TTFB P95" width="110"><template #default="{ row }">{{ fmtMs(row.p95TtfbMs) }}</template></el-table-column>
          <el-table-column label="平均总耗时" width="120"><template #default="{ row }">{{ fmtMs(row.avgTotalMs) }}</template></el-table-column>
          <el-table-column label="最后检查" min-width="165"><template #default="{ row }">{{ fmtDateTime(row.lastCheckedUtc) }}</template></el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><span class="ps-card-title">分层探测明细</span></template>
        <el-table :data="results.items" size="small" empty-text="暂无探测明细" max-height="420">
          <el-table-column prop="targetName" label="目标" min-width="160" />
          <el-table-column label="结果" width="75"><template #default="{ row }"><el-tag size="small" :type="row.success ? 'success' : 'danger'">{{ row.success ? 'OK' : 'FAIL' }}</el-tag></template></el-table-column>
          <el-table-column prop="statusCode" label="HTTP" width="75" />
          <el-table-column label="DNS" width="80"><template #default="{ row }">{{ fmtMs(row.dnsMs) }}</template></el-table-column>
          <el-table-column label="TCP" width="80"><template #default="{ row }">{{ fmtMs(row.connectMs) }}</template></el-table-column>
          <el-table-column label="TLS" width="80"><template #default="{ row }">{{ fmtMs(row.tlsMs) }}</template></el-table-column>
          <el-table-column label="TTFB" width="90"><template #default="{ row }">{{ fmtMs(row.ttfbMs) }}</template></el-table-column>
          <el-table-column label="下载" width="90"><template #default="{ row }">{{ fmtMs(row.downloadMs) }}</template></el-table-column>
          <el-table-column label="总计" width="90"><template #default="{ row }">{{ fmtMs(row.totalMs) }}</template></el-table-column>
          <el-table-column prop="errorMessage" label="错误" min-width="160" show-overflow-tooltip />
          <el-table-column label="时间" width="165"><template #default="{ row }">{{ fmtDateTime(row.startedUtc) }}</template></el-table-column>
        </el-table>
      </el-card>

      <el-card class="ps-card" style="margin-top:16px">
        <template #header><span class="ps-card-title">真实浏览器延迟</span></template>
        <el-table :data="clientTimings" size="small" empty-text="尚无浏览器上报；可在上方点击“浏览器测量”">
          <el-table-column prop="pageName" label="页面" min-width="150" />
          <el-table-column prop="targetUrl" label="URL" min-width="250" show-overflow-tooltip />
          <el-table-column prop="browser" label="浏览器" width="90" />
          <el-table-column label="TTFB" width="90"><template #default="{ row }">{{ fmtMs(row.ttfbMs) }}</template></el-table-column>
          <el-table-column label="下载" width="90"><template #default="{ row }">{{ fmtMs(row.downloadMs) }}</template></el-table-column>
          <el-table-column label="Load" width="90"><template #default="{ row }">{{ fmtMs(row.loadMs) }}</template></el-table-column>
          <el-table-column label="Stable" width="90"><template #default="{ row }">{{ fmtMs(row.stableMs) }}</template></el-table-column>
          <el-table-column label="时间" width="165"><template #default="{ row }">{{ fmtDateTime(row.recordedAtUtc) }}</template></el-table-column>
        </el-table>
      </el-card>
    </div>

    <el-dialog v-model="editVisible" :title="editingId ? '编辑探针' : '新增探针'" width="620px">
      <el-form label-width="120px">
        <el-form-item label="名称"><el-input v-model="form.name" /></el-form-item>
        <el-form-item label="URL"><el-input v-model="form.url" /></el-form-item>
        <el-form-item label="类型">
          <el-select v-model="form.probeKind">
            <el-option value="Login" label="登录页" /><el-option value="Home" label="首页" />
            <el-option value="Page" label="页面" /><el-option value="List" label="列表" />
            <el-option value="Document" label="文档（Range 小样本）" /><el-option value="Api" label="API" />
          </el-select>
        </el-form-item>
        <el-form-item label="期望状态">
          <el-input-number v-model="form.expectedStatusMin" :min="100" :max="599" />
          <span style="margin:0 8px">至</span>
          <el-input-number v-model="form.expectedStatusMax" :min="100" :max="599" />
        </el-form-item>
        <el-form-item label="超时秒"><el-input-number v-model="form.timeoutSeconds" :min="1" :max="120" /></el-form-item>
        <el-form-item label="间隔分钟"><el-input-number v-model="form.intervalMinutes" :min="1" :max="1440" /></el-form-item>
        <el-form-item label="启用"><el-switch v-model="form.enabled" /></el-form-item>
        <el-form-item label="备注"><el-input v-model="form.notes" type="textarea" :rows="3" /></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editVisible = false">取消</el-button>
        <el-button type="primary" @click="save">保存</el-button>
      </template>
    </el-dialog>
  </PageShell>
</template>
