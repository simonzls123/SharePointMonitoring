<script setup lang="ts">
import { ref, reactive, computed, onMounted } from 'vue'
import { ElMessage } from 'element-plus'
import { fetchNotificationSettings, saveNotificationSettings, sendTestNotification, fetchNotificationLog } from '@/api/monitoring'
import { useUserStore } from '@/store/user'
import PageShell from '@/components/PageShell.vue'
import { fmtDateTime } from '@/utils/time'

const user = useUserStore()
const loading = ref(false)
// —— 页签与发送记录列表 UI 状态（2026-09-22）
const tab = ref('smtp')
const logKeyword = ref(''); const logPage = ref(1); const logPageSize = ref(20)
const failedLogCount = computed(() => (logRows.value || []).filter((r: any) => !r.success).length)
const filteredLogs = computed(() => {
  const k = logKeyword.value.trim().toLowerCase()
  const all = logRows.value || []
  if (!k) return all
  return all.filter((r: any) => `${r.recipient} ${r.subject} ${r.category} ${r.error} ${r.level}`.toLowerCase().includes(k))
})
const pagedLogs = computed(() => filteredLogs.value.slice((logPage.value - 1) * logPageSize.value, logPage.value * logPageSize.value))
const saving = ref(false)
const testing = ref(false)
const passwordSet = ref(false)
const meta = reactive<{ overridden: boolean; updatedBy?: string; updatedAt?: string; note?: string }>({ overridden: false })
const testTo = ref('')

const form = reactive<any>({
  enabled: false,
  smtpHost: '',
  smtpPort: 25,
  useSsl: false,
  username: '',
  password: '',            // 留空=保留原密码
  fromAddress: '',
  fromName: 'SharePoint Monitoring',
  platformUrl: '',
  recipients: [] as any[],
})

async function load() {
  loading.value = true
  try {
    const d = await fetchNotificationSettings()
    form.enabled = !!d.enabled
    form.smtpHost = d.smtpHost || ''
    form.smtpPort = d.smtpPort || 25
    form.useSsl = !!d.useSsl
    form.username = d.username || ''
    form.password = ''
    form.fromAddress = d.fromAddress || ''
    form.fromName = d.fromName || 'SharePoint Monitoring'
    form.platformUrl = d.platformUrl || ''
    form.recipients = (d.recipients || []).map((r: any) => ({
      email: r.email, displayName: r.displayName || '',
      minLevel: r.minLevel || 'Yellow', objectTypeFilter: r.objectTypeFilter || '',
      escalateAfterMinutes: r.escalateAfterMinutes || 0,
    }))
    passwordSet.value = !!d.passwordSet
    meta.overridden = !!d.overridden
    meta.updatedBy = d.updatedBy
    meta.updatedAt = d.updatedAt
    meta.note = d.note
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}

function addRecipient() {
  form.recipients.push({ email: '', displayName: '', minLevel: 'Yellow', objectTypeFilter: '', escalateAfterMinutes: 0 })
}
function removeRecipient(i: number) { form.recipients.splice(i, 1) }

function payload() {
  return {
    enabled: form.enabled,
    smtpHost: form.smtpHost?.trim() || null,
    smtpPort: Number(form.smtpPort) || null,
    useSsl: form.useSsl,
    username: form.username?.trim() || null,
    password: form.password ? form.password : null,   // 留空=不改
    fromAddress: form.fromAddress?.trim() || null,
    fromName: form.fromName?.trim() || null,
    platformUrl: form.platformUrl?.trim() || null,
    recipients: form.recipients
      .filter((r: any) => r.email && r.email.trim())
      .map((r: any) => ({
        email: r.email.trim(), displayName: r.displayName || null,
        minLevel: r.minLevel, objectTypeFilter: r.objectTypeFilter || null,
        escalateAfterMinutes: Number(r.escalateAfterMinutes) || 0,
      })),
  }
}

async function save() {
  if (form.enabled && !form.smtpHost?.trim()) { ElMessage.warning('启用前请先填写 SMTP 主机'); return }
  saving.value = true
  try {
    await saveNotificationSettings(payload())
    ElMessage.success('已保存，改动即时生效（无需重启）')
    form.password = ''
    await load()
  } catch (e: any) { ElMessage.error(e?.response?.data?.message || '保存失败（需 SystemAdmin）') }
  finally { saving.value = false }
}

async function test0() {
  testing.value = true
  try {
    const r = await sendTestNotification(testTo.value?.trim() || undefined)
    ElMessage.success(r.message || '测试邮件已发送')
  } catch (e: any) {
    ElMessage.error(e?.response?.data?.message || '测试发送失败')
  } finally { testing.value = false }
}
async function saveThenTest() {
  await save()
  await test()
}

// —— 发送记录 ——
const logLoading = ref(false)
const logRows = ref<any[]>([])
async function loadLog() {
  logLoading.value = true
  try { logRows.value = (await fetchNotificationLog(100)).items || [] }
  catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { logLoading.value = false }
}
function catLabel(c: string) {
  return ({ Alert: '预警', Recovery: '恢复', Event: '事件', Test: '测试', Digest: '摘要' } as any)[c] || c || '-'
}
function catType(c: string) {
  return ({ Alert: 'danger', Recovery: 'success', Event: 'warning', Test: 'info', Digest: 'info' } as any)[c] || 'info'
}

async function test() { await test0(); await loadLog() }  // 发送后刷新记录

onMounted(() => { load(); loadLog() })
</script>

<template>
  <PageShell title="通知设置" icon="Message" sub="邮件通知集中配置（存数据库、改动即时生效、无需重启）；发送记录可搜索、可翻页">
    <template #actions>
      <el-tag v-if="user.role !== 'SystemAdmin'" type="warning">当前角色只读，切换 SystemAdmin 可修改</el-tag>
      <el-button type="primary" size="small" :loading="saving" @click="save">保存设置</el-button>
    </template>

    <el-tabs v-model="tab" class="ps-tabs">
      <el-tab-pane name="smtp">
        <template #label><span class="ps-tab-label">SMTP 服务器</span></template>
        <div class="ps-pane">
  <el-card class="ps-card" v-loading="loading">
    <div class="ps-card-sub" style="margin-bottom:14px">
      配置存数据库并覆盖服务器默认值，<b>改动即时生效、无需重启</b>；启用后 25 条预警规则的新预警/恢复通知会按收件人的「最低等级/对象过滤」自动发邮件。密码只读不回显，保存时留空＝保留原密码。
    </div>

    <el-form label-width="110px" class="smtp-grid">
      <el-form-item label="启用邮件通知">
        <el-switch v-model="form.enabled" />
        <span style="margin-left:10px;color:#909399;font-size:12px">关闭时一封都不发（仅页面展示预警）</span>
      </el-form-item>
      <el-form-item label="SMTP 主机" required>
        <el-input v-model="form.smtpHost" placeholder="如 smtp.contoso.local" />
      </el-form-item>
      <el-form-item label="端口 / SSL">
        <el-input-number v-model="form.smtpPort" :min="1" :max="65535" :controls="false" style="width:120px" />
        <span style="margin:0 8px 0 16px">SSL</span>
        <el-switch v-model="form.useSsl" />
        <span style="margin-left:10px;color:#909399;font-size:12px">25 明文 / 587 STARTTLS / 465 SSL</span>
      </el-form-item>
      <el-form-item label="用户名">
        <el-input v-model="form.username" placeholder="留空＝匿名 / 集成认证" />
      </el-form-item>
      <el-form-item label="密码">
        <el-input v-model="form.password" type="password" show-password
          :placeholder="passwordSet ? '已配置，留空＝保留原密码' : '未配置（按 SMTP 要求填写）'" />
      </el-form-item>
      <el-form-item label="发件人地址">
        <el-input v-model="form.fromAddress" placeholder="如 no-reply@contoso.local" />
      </el-form-item>
      <el-form-item label="发件人名称">
        <el-input v-model="form.fromName" placeholder="如 SharePoint Monitoring" />
      </el-form-item>
      <el-form-item label="平台链接">
        <el-input v-model="form.platformUrl" placeholder="邮件正文里的看板地址，如 http://监控主机:5173" />
      </el-form-item>
    </el-form>

    <el-divider />
    <div style="display:flex;gap:12px;align-items:center;flex-wrap:wrap">
      <el-button type="primary" :loading="saving" @click="save">保存设置</el-button>
      <el-button :loading="testing" @click="test">发送测试邮件</el-button>
      <el-input v-model="testTo" placeholder="测试收件人（可空，默认首个收件人）" style="width:280px" />
      <el-button type="success" plain :loading="saving || testing" @click="saveThenTest">保存并测试</el-button>
      <span v-if="meta.overridden" style="color:#909399;font-size:12px">上次由 {{ meta.updatedBy }} 于 {{ meta.updatedAt }} 修改</span>
    </div>
  </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="recipients">
        <template #label>
          <span class="ps-tab-label">收件人
            <el-tag size="small" round class="ps-tab-badge">{{ form.recipients.length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
  <el-card class="ps-card">
    <div class="ps-toolbar">
      <span class="ps-card-sub">按等级 / 对象类型路由；「升级(分钟)」＝预警持续未恢复达该分钟数才通知此人，0＝立即通知（用于二线/经理升级）</span>
      <div class="ps-toolbar-right">
        <el-button size="small" @click="addRecipient">+ 添加收件人</el-button>
        <el-button type="primary" size="small" :loading="saving" @click="save">保存</el-button>
      </div>
    </div>
    <el-table :data="form.recipients" size="small" empty-text="还没有收件人——启用通知前请先添加">
      <el-table-column label="邮箱" min-width="200">
        <template #default="{ row }"><el-input v-model="row.email" size="small" placeholder="someone@contoso.local" /></template>
      </el-table-column>
      <el-table-column label="显示名" width="140">
        <template #default="{ row }"><el-input v-model="row.displayName" size="small" placeholder="运维组" /></template>
      </el-table-column>
      <el-table-column label="最低等级" width="120">
        <template #default="{ row }">
          <el-select v-model="row.minLevel" size="small">
            <el-option label="黄及以上" value="Yellow" /><el-option label="仅红色" value="Red" />
          </el-select>
        </template>
      </el-table-column>
      <el-table-column label="对象过滤" width="120">
        <template #default="{ row }">
          <el-select v-model="row.objectTypeFilter" size="small" clearable placeholder="全部">
            <el-option label="Site" value="Site" /><el-option label="DB" value="DB" /><el-option label="Server" value="Server" />
          </el-select>
        </template>
      </el-table-column>
      <el-table-column label="升级(分钟)" width="120">
        <template #default="{ row }"><el-input-number v-model="row.escalateAfterMinutes" :min="0" size="small" :controls="false" style="width:90px" /></template>
      </el-table-column>
      <el-table-column label="" width="70">
        <template #default="{ $index }"><el-button size="small" type="danger" link @click="removeRecipient($index)">删除</el-button></template>
      </el-table-column>
    </el-table>
  </el-card>
        </div>
      </el-tab-pane>

      <el-tab-pane name="logs">
        <template #label>
          <span class="ps-tab-label">发送记录
            <el-tag v-if="failedLogCount > 0" size="small" round type="danger" class="ps-tab-badge">{{ failedLogCount }} 失败</el-tag>
            <el-tag v-else size="small" round class="ps-tab-badge">{{ (logRows || []).length }}</el-tag>
          </span>
        </template>
        <div class="ps-pane">
  <el-card class="ps-card" v-loading="logLoading">
    <div class="ps-toolbar">
      <el-input v-model="logKeyword" clearable class="ps-search" placeholder="搜索收件人 / 主题 / 类型 / 错误" @input="logPage = 1" />
      <div class="ps-toolbar-right"><el-button size="small" @click="loadLog">刷新</el-button></div>
    </div>
    <el-table :data="pagedLogs" size="small" empty-text="暂无发送记录">
      <el-table-column label="时间" width="170">
        <template #default="{ row }">{{ fmtDateTime(row.sentAt) }}</template>
      </el-table-column>
      <el-table-column label="类型" width="80">
        <template #default="{ row }"><el-tag size="small" :type="catType(row.category)">{{ catLabel(row.category) }}</el-tag></template>
      </el-table-column>
      <el-table-column label="等级" width="70">
        <template #default="{ row }"><el-tag v-if="row.level" size="small" :type="row.level==='Red'?'danger':'warning'">{{ row.level }}</el-tag></template>
      </el-table-column>
      <el-table-column prop="recipient" label="收件人" min-width="180" show-overflow-tooltip />
      <el-table-column prop="subject" label="主题" min-width="240" show-overflow-tooltip />
      <el-table-column label="结果" width="90">
        <template #default="{ row }"><el-tag size="small" :type="row.success?'success':'danger'">{{ row.success?'成功':'失败' }}</el-tag></template>
      </el-table-column>
      <el-table-column prop="error" label="错误" min-width="160" show-overflow-tooltip />
    </el-table>
    <div class="ps-pager">
      <el-pagination background layout="total, sizes, prev, pager, next" :total="filteredLogs.length"
        v-model:current-page="logPage" v-model:page-size="logPageSize" :page-sizes="[20, 50, 100]" />
    </div>
  </el-card>
        </div>
      </el-tab-pane>
    </el-tabs>
  </PageShell>
</template>

<style scoped>
/* SMTP 表单一屏放得下：两栏排布，省掉原来「一直往下拉」的长表单 */
.smtp-grid { display: grid; grid-template-columns: 1fr 1fr; gap: 0 24px; max-width: 1180px; }
.smtp-grid :deep(.el-form-item) { margin-bottom: 14px; }
.smtp-grid :deep(.el-form-item__content) { flex-wrap: wrap; }
.smtp-grid :deep(.el-form-item:first-child),
.smtp-grid :deep(.el-form-item:last-child) { grid-column: 1 / -1; }
@media (max-width: 1280px) { .smtp-grid { grid-template-columns: 1fr; } }
</style>
