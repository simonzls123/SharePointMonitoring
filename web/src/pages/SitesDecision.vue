<script setup lang="ts">
import { ref, onMounted, reactive } from 'vue'
import { fetchSites } from '@/api/monitoring'
import { useRouter } from 'vue-router'
import PageShell from '@/components/PageShell.vue'

const router = useRouter()
const loading = ref(false)
const total = ref(0)
const items = ref<any[]>([])
const filter = reactive({ keyword: '', recommendation: '', page: 1, pageSize: 20 })

const recommendations = ['', '保持现状', '需要治理', '优先归档冷数据', '治理版本策略', '规划独立 Content DB', '评估独立 Web Application/App Pool', '高优先级拆分']

async function load() {
  loading.value = true
  try {
    const data = await fetchSites(filter)
    items.value = data.items
    total.value = data.total
  } catch { /* 错误提示由 api/client 统一弹出 */ }
  finally { loading.value = false }
}

function tagType(rec?: string) {
  if (!rec) return ''
  if (rec === '高优先级拆分') return 'danger'
  if (rec.includes('独立') || rec.includes('规划')) return 'warning'
  if (rec.includes('归档') || rec.includes('版本') || rec.includes('治理')) return 'warning'
  return 'success'
}

onMounted(load)
</script>

<template>
  <PageShell title="Site 决策中心" icon="OfficeBuilding"
    sub="按容量/增长/风险给出治理建议；可按 Site URL 搜索、按建议类型筛选，点行进入站点详情">
    <template #actions>
      <el-button size="small" @click="load">刷新</el-button>
    </template>

    <el-card class="ps-card">
      <div class="ps-toolbar">
        <el-input v-model="filter.keyword" placeholder="按 Site URL 搜索" clearable class="ps-search" @keyup.enter="load" @clear="load" />
        <el-select v-model="filter.recommendation" placeholder="按建议筛选" clearable style="width:220px" @change="load">
          <el-option v-for="r in recommendations" :key="r" :label="r || '全部'" :value="r" />
        </el-select>
        <div class="ps-toolbar-right"><el-button type="primary" @click="load">查询</el-button></div>
      </div>
      <div class="ps-chip-row" style="margin-bottom:12px">
        <div v-for="r in recommendations.slice(1)" :key="r" class="ps-chip"
          :style="filter.recommendation === r ? 'border-color:#409eff;color:#409eff' : ''"
          @click="filter.recommendation = (filter.recommendation === r ? '' : r); load()">{{ r }}</div>
        <div class="ps-chip static">共 {{ total }} 个站点</div>
      </div>
    <el-table :data="items" v-loading="loading" :row-style="{ cursor: 'pointer' }" @row-click="(row: any) => router.push(`/sites/${row.id}`)">
      <el-table-column prop="url" label="Site URL" min-width="280" />
      <el-table-column prop="contentDb" label="Content DB" width="160" />
      <el-table-column prop="storageGb" label="容量 GB" width="110" sortable />
      <el-table-column prop="growth30Gb" label="30 天增长 GB" width="130" sortable />
      <el-table-column prop="riskScore" label="风险评分" width="100" sortable>
        <template #default="{ row }">
          <el-tag :type="row.riskScore>85?'danger':row.riskScore>60?'warning':row.riskScore>30?'info':'success'">{{ row.riskScore }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="建议动作" min-width="180">
        <template #default="{ row }"><el-tag :type="tagType(row.recommendation)">{{ row.recommendation || '-' }}</el-tag></template>
      </el-table-column>
    </el-table>

      <div class="ps-pager">
        <el-pagination background
          :total="total" v-model:current-page="filter.page" v-model:page-size="filter.pageSize"
          :page-sizes="[10, 20, 50, 100]" layout="total, sizes, prev, pager, next, jumper" @change="load" />
      </div>
    </el-card>
  </PageShell>
</template>
