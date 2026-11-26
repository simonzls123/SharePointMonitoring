<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  compareLoadTests, copyLoadTest, createLoadTest, deleteLoadTest, exportLoadTest,
  fetchLoadTest, fetchLoadTests, finishLoadTest, startLoadTest, updateLoadTest
} from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'

const loading = ref(false)
const rows = ref<any[]>([])
const selected = ref<number[]>([])
const detail = ref<any>(null)
const detailVisible = ref(false)
const compare = ref<any>(null)
const compareVisible = ref(false)
const editVisible = ref(false)
const editingId = ref<number | null>(null)
const form = reactive<any>({
  name: '', targetUrl: 'http://192.0.2.4/', targetConcurrentUsers: 5000,
  testedVersion: '', siteUrl: '', contentLibrary: '', scenarioJson: '', notes: ''
})
const canCompare = computed(() => selected.value.length >= 2 && selected.value.length <= 5)

async function load() {
  loading.value = true
  try {
    rows.value = (await fetchLoadTests(200)).items ?? []
  } finally { loading.value = false }
}

function openCreate() {
  editingId.value = null
  Object.assign(form, {
    name: '', targetUrl: 'http://192.0.2.4/', targetConcurrentUsers: 5000,
    testedVersion: '', siteUrl: '', contentLibrary: '',
    scenarioJson: JSON.stringify({
      recipe: { pages: 40, documents: 25, search: 15, writes: 10, officeOnline: 5, api: 5 },
      users: 'multi-user', cache: 'warm', serverMode: 'all-wfe'
    }, null, 2),
    notes: ''
  })
  editVisible.value = true
}

function openEdit(row: any) {
  editingId.value = row.id
  Object.assign(form, {
    name: row.name, targetUrl: row.targetUrl, targetConcurrentUsers: row.targetConcurrentUsers,
    testedVersion: row.testedVersion ?? '', siteUrl: row.siteUrl ?? '',
    contentLibrary: row.contentLibrary ?? '', scenarioJson: row.scenarioJson ?? '', notes: row.notes ?? ''
  })
  editVisible.value = true
}

async function save() {
  if (!form.name.trim() || !form.targetUrl.trim() || Number(form.targetConcurrentUsers) <= 0) {
    ElMessage.warning('请填写场景名称、目标地址和目标并发')
    return
  }
  try {
    if (editingId.value) await updateLoadTest(editingId.value, { ...form })
    else await createLoadTest({ ...form })
    editVisible.value = false
    ElMessage.success(editingId.value ? '压测档案已更新' : '压测档案已创建')
    await load()
  } catch (e: any) {
    ElMessage.error(e.response?.data?.message || '保存失败')
  }
}

async function openDetail(row: any) {
  detail.value = await fetchLoadTest(row.id)
  detailVisible.value = true
}

async function start(row: any) {
  await ElMessageBox.confirm(`开始执行「${row.name}」？`, '开始压测', { type: 'warning' })
  await startLoadTest(row.id)
  ElMessage.success('压测档案已进入 Running')
  await load()
}

async function finish(row: any) {
  await ElMessageBox.confirm('确认结束并按已归档的分档结果生成结论？', '结束压测', { type: 'warning' })
  const result = await finishLoadTest(row.id, { status: 'Completed' })
  ElMessage.success(`已结束：${result.status}`)
  await load()
}

async function copy(row: any) {
  await copyLoadTest(row.id)
  ElMessage.success('已复制场景，结果不会被复制')
  await load()
}

async function remove(row: any) {
  await ElMessageBox.confirm(`删除压测档案「${row.name}」及其分档结果？`, '删除确认', {
    type: 'warning', confirmButtonText: '删除'
  })
  await deleteLoadTest(row.id)
  ElMessage.success('已删除')
  await load()
}

async function runCompare() {
  compare.value = await compareLoadTests(selected.value)
  compareVisible.value = true
}

function download(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const a = document.createElement('a')
  a.href = url
  a.download = fileName
  document.body.appendChild(a)
  a.click()
  a.remove()
  URL.revokeObjectURL(url)
}

async function exportFile(row: any, format: 'md' | 'pdf' | 'xlsx') {
  try {
    const res = await exportLoadTest(row.id, format)
    download(res.data, `load-test-${row.id}.${format}`)
  } catch (e: any) {
    ElMessage.error(e.response?.data?.message || '导出失败')
  }
}

function statusType(status?: string) {
  return status === 'Completed' ? 'success' : status === 'Failed' ? 'danger'
    : status === 'Running' ? 'warning' : 'info'
}

onMounted(load)
</script>

<template>
  <PageShell title="压测中心" icon="DataAnalysis"
    sub="创建/复制场景、执行分档、查看资源证据、对比档案并导出 Markdown / PDF / Excel">
    <template #actions>
      <el-button size="small" type="primary" @click="openCreate">新建场景</el-button>
      <el-button size="small" :disabled="!canCompare" @click="runCompare">对比所选（2-5）</el-button>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <div v-loading="loading">
      <el-alert type="info" :closable="false" show-icon style="margin-bottom:14px"
        title="只有真实执行的档案才产生结论；Draft 不会被当作通过，资源异常会保留同期 WFE/SQL P95 证据。" />
      <el-card class="ps-card">
        <el-table :data="rows" size="small" empty-text="暂无压测档案"
          @selection-change="(v: any[]) => selected = v.map(x => x.id)">
          <el-table-column type="selection" width="46" />
          <el-table-column prop="id" label="ID" width="65" />
          <el-table-column prop="name" label="场景" min-width="210" show-overflow-tooltip />
          <el-table-column prop="targetUrl" label="目标" min-width="250" show-overflow-tooltip />
          <el-table-column prop="targetConcurrentUsers" label="目标并发" width="100" />
          <el-table-column label="状态" width="100">
            <template #default="{ row }"><el-tag size="small" :type="statusType(row.status)">{{ row.status }}</el-tag></template>
          </el-table-column>
          <el-table-column prop="stepCount" label="档位" width="70" />
          <el-table-column label="最高通过档" width="110">
            <template #default="{ row }">{{ row.maxPassedPercent == null ? '—' : `${row.maxPassedPercent}%` }}</template>
          </el-table-column>
          <el-table-column label="P95 峰值" width="100">
            <template #default="{ row }">{{ row.maxP95Ms == null ? '—' : `${row.maxP95Ms} ms` }}</template>
          </el-table-column>
          <el-table-column prop="bottleneck" label="限制层" width="130" show-overflow-tooltip />
          <el-table-column label="开始" width="165">
            <template #default="{ row }">{{ fmtDateTime(row.startedUtc) }}</template>
          </el-table-column>
          <el-table-column label="操作" width="360" fixed="right">
            <template #default="{ row }">
              <el-button link size="small" @click="openDetail(row)">详情</el-button>
              <el-button link size="small" @click="openEdit(row)">编辑</el-button>
              <el-button link size="small" @click="copy(row)">复制</el-button>
              <el-button v-if="row.status === 'Draft'" link size="small" type="warning" @click="start(row)">开始</el-button>
              <el-button v-if="row.status === 'Running'" link size="small" type="success" @click="finish(row)">结束</el-button>
              <el-dropdown trigger="click" style="margin-left:8px">
                <el-button link size="small">导出</el-button>
                <template #dropdown>
                  <el-dropdown-menu>
                    <el-dropdown-item @click="exportFile(row, 'md')">Markdown</el-dropdown-item>
                    <el-dropdown-item @click="exportFile(row, 'pdf')">PDF</el-dropdown-item>
                    <el-dropdown-item @click="exportFile(row, 'xlsx')">Excel</el-dropdown-item>
                  </el-dropdown-menu>
                </template>
              </el-dropdown>
              <el-button link size="small" type="danger" @click="remove(row)">删除</el-button>
            </template>
          </el-table-column>
        </el-table>
      </el-card>
    </div>

    <el-dialog v-model="editVisible" :title="editingId ? '编辑压测场景' : '新建压测场景'" width="760px">
      <el-form label-width="120px">
        <el-form-item label="场景名称"><el-input v-model="form.name" maxlength="200" /></el-form-item>
        <el-form-item label="目标 URL"><el-input v-model="form.targetUrl" /></el-form-item>
        <el-form-item label="目标并发"><el-input-number v-model="form.targetConcurrentUsers" :min="1" /></el-form-item>
        <el-form-item label="站点"><el-input v-model="form.siteUrl" placeholder="例如 http://dms.example/sites/xxx" /></el-form-item>
        <el-form-item label="内容库"><el-input v-model="form.contentLibrary" placeholder="使用真实权限的独立测试内容库" /></el-form-item>
        <el-form-item label="受测版本"><el-input v-model="form.testedVersion" placeholder="SharePoint/发布版本" /></el-form-item>
        <el-form-item label="场景 JSON">
          <el-input v-model="form.scenarioJson" type="textarea" :rows="8"
            placeholder="请求比例、读写比例、用户角色、文件大小、缓存、N-1 等" />
        </el-form-item>
        <el-form-item label="备注"><el-input v-model="form.notes" type="textarea" :rows="3" /></el-form-item>
      </el-form>
      <template #footer>
        <el-button @click="editVisible = false">取消</el-button>
        <el-button type="primary" @click="save">保存</el-button>
      </template>
    </el-dialog>

    <el-drawer v-model="detailVisible" title="压测档案详情" size="72%">
      <template v-if="detail">
        <el-descriptions :column="3" border size="small">
          <el-descriptions-item label="场景">{{ detail.run.name }}</el-descriptions-item>
          <el-descriptions-item label="状态">{{ detail.run.status }}</el-descriptions-item>
          <el-descriptions-item label="目标并发">{{ detail.run.targetConcurrentUsers }}</el-descriptions-item>
          <el-descriptions-item label="目标 URL" :span="2">{{ detail.run.targetUrl }}</el-descriptions-item>
          <el-descriptions-item label="限制层">{{ detail.run.bottleneck || '—' }}</el-descriptions-item>
          <el-descriptions-item label="结论" :span="3">{{ detail.run.conclusion || '尚未结束，不能签发结论' }}</el-descriptions-item>
        </el-descriptions>
        <el-table :data="detail.steps" size="small" style="margin-top:14px">
          <el-table-column prop="percentOfTarget" label="档位 %" width="82" />
          <el-table-column prop="concurrency" label="并发" width="72" />
          <el-table-column prop="requestCount" label="请求" width="95" />
          <el-table-column label="错误率" width="90">
            <template #default="{ row }">{{ row.requestCount ? (row.errorCount * 100 / row.requestCount).toFixed(2) : '—' }}%</template>
          </el-table-column>
          <el-table-column prop="rpsAvg" label="RPS" width="82" />
          <el-table-column prop="p95Ms" label="P95 ms" width="88" />
          <el-table-column prop="p99Ms" label="P99 ms" width="88" />
          <el-table-column prop="wfeCpuP95" label="WFE CPU P95" width="115" />
          <el-table-column prop="sqlCpuP95" label="SQL CPU P95" width="115" />
          <el-table-column prop="status" label="状态" width="85" />
          <el-table-column prop="notes" label="备注" min-width="160" show-overflow-tooltip />
        </el-table>
        <pre class="scenario">{{ detail.run.scenarioJson || '{}' }}</pre>
      </template>
    </el-drawer>

    <el-drawer v-model="compareVisible" title="压测档案对比" size="78%">
      <template v-if="compare">
        <el-table :data="compare.rows" size="small">
          <el-table-column prop="percentOfTarget" label="档位 %" width="85" fixed />
          <el-table-column v-for="run in compare.runs" :key="run.id" :label="`${run.name}（#${run.id}）`" min-width="230">
            <template #default="{ row }">
              <template v-for="v in row.values.filter((x: any) => x.runId === run.id)" :key="v.runId">
                <div>状态 {{ v.status || '—' }} · RPS {{ v.rpsAvg ?? '—' }}</div>
                <div>P95 {{ v.p95Ms ?? '—' }} ms · 错误 {{ v.errorRate ?? '—' }}%</div>
                <div>WFE {{ v.wfeCpuP95 ?? '—' }}% · SQL {{ v.sqlCpuP95 ?? '—' }}%</div>
              </template>
            </template>
          </el-table-column>
        </el-table>
      </template>
    </el-drawer>
  </PageShell>
</template>

<style scoped>
.scenario {
  margin-top: 18px;
  padding: 14px;
  background: var(--el-fill-color-lighter);
  border-radius: 8px;
  white-space: pre-wrap;
  word-break: break-word;
}
</style>
