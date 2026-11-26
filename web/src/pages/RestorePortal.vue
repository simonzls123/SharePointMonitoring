<script setup lang="ts">
import { ref, onMounted, computed } from 'vue'
import { useRoute } from 'vue-router'
import { ElMessage } from 'element-plus'
import { fetchArchiveItem, requestRestore, executeArchiveJob } from '@/api/monitoring'
import PageShell from '@/components/PageShell.vue'

const route = useRoute()
const archiveId = computed(() => String(route.query.archiveId || ''))
const item = ref<any>(null)
const loading = ref(false)
const restoring = ref(false)
const done = ref<{ ok: boolean; msg: string } | null>(null)

async function load() {
  if (!archiveId.value) return
  loading.value = true
  try { item.value = await fetchArchiveItem(archiveId.value) }
  catch { item.value = null }
  finally { loading.value = false }
}

async function doRestore() {
  restoring.value = true; done.value = null
  try {
    const job = await requestRestore(archiveId.value, 'Rename')
    // 生产语义：还原由**服务器上的归档 Agent**执行（SOM）。中心进程默认没有 SharePoint 访问通道，
    // 所以这里先等 Agent 领取并执行（通常 5-15 秒）；等不到才退回"单进程执行"（演示/验收环境才允许）。
    // 现场缺陷（2026-09-22）：原来直接调 execute → 中心在**本地模拟目录**上"还原成功"并标记 Restored，
    // 而 SharePoint 里文件还是占位 —— 前端显示成功但什么都没发生。
    for (let i = 0; i < 30; i++) {
      await new Promise((r) => setTimeout(r, 2000))
      const cur = await fetchArchiveItem(archiveId.value).catch(() => null)
      if (cur) item.value = cur
      if (cur?.status === 'Restored') {
        done.value = { ok: true, msg: '已还原到：' + (cur.originalUrl || item.value?.originalUrl) }
        await load()
        return
      }
      if (cur?.status === 'RestoreFailed') {
        done.value = { ok: false, msg: '还原失败：' + (cur.lastError || '请查看归档项详情与审计日志') }
        return
      }
      // 约 8 秒还没被 Agent 领走 → 试一次单进程执行；生产会被拒绝并给出明确原因（不会假成功）
      if (i === 3) {
        // ★ 注意：这里**不能**把失败当错误——中心进程没有 SharePoint 通道时会明确拒绝（防止假成功），
        //   而真正的还原正由服务器上的 Agent 在做。把原因当提示显示，然后继续等。
        try {
          const res = await executeArchiveJob(job.jobId)
          if (res?.success) {
            done.value = { ok: true, msg: '已还原到：' + (res.restoredServerRelativeUrl || item.value?.originalUrl) }
            await load()
            return
          }
          if (res?.message) ElMessage.info(res.message)
        } catch (e: any) {
          const m = e?.response?.data?.message
          ElMessage.info(m || `任务已提交（#${job.jobId}），正在等待服务器上的归档 Agent 执行（通常 5-15 秒）`)
        }
      }
    }
    done.value = { ok: false, msg: `任务已提交（#${job.jobId}），正在等待服务器上的归档 Agent 执行；稍后刷新本页查看结果。` }
  } catch (e: any) {
    done.value = { ok: false, msg: e?.response?.data?.message || '还原请求失败（可能无目标库权限）' }
  } finally { restoring.value = false }
}
function mb(n?: number) { return n ? (n / 1024 / 1024).toFixed(1) + ' MB' : '-' }
function fmt(t?: string) { return t ? new Date(t).toLocaleString() : '-' }
onMounted(load)
</script>

<template>
  <PageShell title="归档文件还原" icon="FolderOpened" sub="从归档存储把文件还原回原位置；同名冲突自动重命名，操作前会校验你的访问权限与文件完整性">
    <el-card class="ps-card" v-loading="loading" style="max-width:820px">
      <el-empty v-if="!archiveId" description="缺少 archiveId 参数（请从文档库占位快捷方式打开）" />
      <el-empty v-else-if="!loading && !item" :description="`未找到归档项：${archiveId}`" />

      <template v-else-if="item">
        <el-descriptions :column="1" border>
          <el-descriptions-item label="文件名">{{ item.fileName }}</el-descriptions-item>
          <el-descriptions-item label="原始位置">{{ item.originalUrl }}</el-descriptions-item>
          <el-descriptions-item label="所属站点">{{ item.siteUrl }}</el-descriptions-item>
          <el-descriptions-item label="大小">{{ mb(item.fileLength) }}</el-descriptions-item>
          <el-descriptions-item label="归档时间">{{ fmt(item.archivedAt) }}</el-descriptions-item>
          <el-descriptions-item label="完整性校验(SHA256)"><span style="font-family:monospace;font-size:12px">{{ item.sha256 }}</span></el-descriptions-item>
          <el-descriptions-item label="当前状态">
            <el-tag :type="item.status === 'Archived' ? 'success' : item.status === 'Restored' ? 'success' : 'info'">{{ item.status }}</el-tag>
          </el-descriptions-item>
        </el-descriptions>

        <el-alert v-if="done" :type="done.ok ? 'success' : 'error'" :title="done.msg" :closable="false" show-icon style="margin-top:16px" />

        <div style="margin-top:20px;text-align:center">
          <el-button v-if="item.status === 'Archived'" type="primary" size="large" :loading="restoring" @click="doRestore">
            还原到原位置
          </el-button>
          <el-tag v-else-if="item.status === 'Restored'" type="success" size="large">已还原</el-tag>
          <div style="color:#909399;font-size:12px;margin-top:10px">
            还原将校验你的访问权限与文件完整性（SHA256），同名冲突时自动重命名保存。
          </div>
        </div>
      </template>
    </el-card>
  </PageShell>
</template>
