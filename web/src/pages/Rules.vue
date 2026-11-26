<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { fetchRules, updateRule } from '@/api/monitoring'
import { useUserStore } from '@/store/user'
import PageShell from '@/components/PageShell.vue'

const user = useUserStore()
const items = ref<any[]>([])
const loading = ref(false)
// —— 列表 UI 状态（2026-09-22：加搜索与分页）
const keyword = ref('')
const page = ref(1)
const pageSize = ref(20)
const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return items.value
  return items.value.filter((r: any) => `${r.ruleCode} ${r.ruleName} ${r.scopeType}`.toLowerCase().includes(k))
})
const paged = computed(() => filtered.value.slice((page.value - 1) * pageSize.value, page.value * pageSize.value))
const disabledCount = computed(() => items.value.filter((r: any) => !r.enabled).length)
async function load() {
  loading.value = true
  try { items.value = (await fetchRules()).items }
  catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}
async function toggleEnabled(row: any) {
  const action = row.enabled ? '启用' : '停用'
  try { await ElMessageBox.confirm(`确认${action}规则「${row.ruleName}」？停用后将不再产生此类预警。`, `${action}确认`, { type: 'warning' }) }
  catch { row.enabled = !row.enabled; return } // 用户取消，恢复开关
  try { await updateRule(row.id, { enabled: row.enabled }); ElMessage.success('已更新') }
  catch { ElMessage.error('需要 SystemAdmin 权限'); row.enabled = !row.enabled }
}
async function saveThresholds(row: any) {
  try { await updateRule(row.id, { yellowThreshold: row.yellowThreshold, redThreshold: row.redThreshold, durationMinutes: row.durationMinutes }); ElMessage.success('阈值已更新') }
  catch { ElMessage.error('需要 SystemAdmin 权限') }
}
onMounted(load)
</script>

<template>
  <PageShell title="预警规则配置" icon="Setting" sub="阈值与持续时间可直接改，启用开关即时生效；邮件通知在「通知设置」页配置">
    <template #actions>
      <el-tag v-if="user.role !== 'SystemAdmin'" type="warning">当前角色为只读，切换到 SystemAdmin 可修改</el-tag>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-card class="ps-card">
      <div class="ps-toolbar">
        <el-input v-model="keyword" clearable class="ps-search" placeholder="搜索规则代码 / 名称 / 对象类型" @input="page = 1" />
        <div class="ps-toolbar-right">
          <el-tag v-if="disabledCount > 0" type="info" size="small">{{ disabledCount }} 条已停用</el-tag>
          <router-link to="/notification" style="font-size:12px;color:#409eff;text-decoration:none">📧 邮件通知设置 →</router-link>
        </div>
      </div>
      <el-table :data="paged" v-loading="loading">
      <el-table-column prop="ruleCode" label="规则代码" width="220" />
      <el-table-column prop="ruleName" label="名称" min-width="200" />
      <el-table-column prop="scopeType" label="对象" width="90" />
      <el-table-column label="阈值（黄/红）" width="220">
        <template #default="{ row }">
          <el-input-number v-model="row.yellowThreshold" size="small" :controls="false" style="width:90px" />
          /
          <el-input-number v-model="row.redThreshold" size="small" :controls="false" style="width:90px" />
        </template>
      </el-table-column>
      <el-table-column label="持续(min)" width="120">
        <template #default="{ row }"><el-input-number v-model="row.durationMinutes" :min="0" size="small" :controls="false" style="width:90px" /></template>
      </el-table-column>
      <el-table-column prop="unit" label="单位" width="80" />
      <el-table-column label="启用" width="80">
        <template #default="{ row }"><el-switch v-model="row.enabled" @change="toggleEnabled(row)" /></template>
      </el-table-column>
      <el-table-column label="操作" width="100">
        <template #default="{ row }"><el-button type="primary" size="small" @click="saveThresholds(row)">保存</el-button></template>
      </el-table-column>
      </el-table>
      <div class="ps-pager">
        <el-pagination background layout="total, sizes, prev, pager, next" :total="filtered.length"
          v-model:current-page="page" v-model:page-size="pageSize" :page-sizes="[20, 50, 100]" />
      </div>
    </el-card>
  </PageShell>
</template>
