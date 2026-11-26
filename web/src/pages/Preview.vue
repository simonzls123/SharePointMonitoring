<script setup lang="ts">
/**
 * 归档文件"自己的预览"（只读）。
 *
 * 渲染引擎：@silurus/ooxml（Rust/WASM + Canvas）。这里用的是**官方 demo 同款**的滚动查看器：
 *   docx → DocxScrollViewer（连续滚动 / 缩放 / 适应页面 / 跳页 / 查找 / 文本选择）
 *   pptx → PptxScrollViewer（连续滚动 / 缩放 / 翻页）
 *   xlsx → XlsxViewer（自带工作表标签 + 缩放滑杆）
 *   pdf  → 浏览器原生（Range 流式）；图片/文本 → 原生；其它 → 直接下载
 * 失败降级链：服务端 LibreOffice 转 PDF（若启用）→ 下载；"结构损坏"时先用修复副本（修复预览）。
 */
import { ref, computed, onMounted, onUnmounted, nextTick, watch } from 'vue'
import { useRoute } from 'vue-router'
import { ElMessage } from 'element-plus'
import { fetchPreviewInfo } from '@/api/monitoring'

const route = useRoute()
// 现场缺陷（2026-09-22）：archiveId 原来只在 setup 时读一次，页内切换归档文件（#/preview/A → #/preview/B）
// 路由参数变了但组件不重建 → 页面上还是**上一个文件**的内容/会话。改成响应式 + 监听路由。
const archiveId = ref(String(route.params.archiveId || ''))
const info = ref<any>(null)
const loading = ref(true)
const error = ref('')
const preparing = ref('')
const host = ref<HTMLElement | null>(null)
const textBox = ref<HTMLElement | null>(null)
const scale = ref(1)
const pageNo = ref(1)
const pageTotal = ref(0)
const pageInput = ref<number | null>(null)
const findQuery = ref('')
const findHits = ref<number | null>(null)
let viewer: any = null

const viewerKind = computed(() => info.value?.viewer || '')
const fileName = computed(() => info.value?.fileName || '')
const ext = computed(() => (fileName.value.split('.').pop() || '').toLowerCase())
const isPaged = computed(() => viewerKind.value === 'docx' || viewerKind.value === 'pptx')
const canFind = computed(() => viewerKind.value === 'docx')
const OFFICE_EXT = ['doc', 'docx', 'docm', 'xls', 'xlsx', 'xlsm', 'ppt', 'pptx', 'pptm', 'odt', 'ods', 'odp', 'rtf']

function fmtSize(n?: number) {
  if (!n && n !== 0) return '-'
  const mb = n / 1024 / 1024
  return mb >= 1 ? mb.toFixed(1) + ' MB' : (n / 1024).toFixed(0) + ' KB'
}
function download() {
  if (!info.value?.downloadUrl) return
  const a = document.createElement('a')
  a.href = info.value.downloadUrl
  a.rel = 'noopener'
  document.body.appendChild(a); a.click(); a.remove()
}

/** 服务端转换（LibreOffice）可用时，Office 可直接看转好的 PDF（最快最稳） */
async function tryServerPdf(): Promise<boolean> {
  if (!info.value?.converterEnabled || !info.value?.officePdfUrl) return false
  const probe = await fetch(info.value.officePdfUrl, { method: 'HEAD' }).catch(() => null)
  if (!probe || !probe.ok) return false
  info.value.viewer = 'pdf'
  info.value.previewUrl = info.value.officePdfUrl
  return true
}

async function destroyViewer() {
  try { viewer?.destroy?.() } catch { }
  viewer = null
}

/** 创建官方同款滚动查看器（参数照抄官方 demo：gap/overscan/文本选择/页阴影/透明背景） */
async function mountOfficeViewer() {
  preparing.value = '正在用浏览器引擎（Rust/WASM）解析并渲染…'
  await nextTick()
  const el = host.value!
  if (viewerKind.value === 'docx') {
    const mod: any = await import('@silurus/ooxml/docx')
    viewer = new mod.DocxScrollViewer(el, {
      gap: 26, enableTextSelection: true, background: 'transparent',
      pageShadow: '0 2px 10px rgba(0,0,0,.18)',
      onVisiblePageChange: (i: number, total: number) => { pageNo.value = i + 1; pageTotal.value = total },
      onScaleChange: (s: number) => { scale.value = s },
      onError: (e: Error) => { error.value = e.message }
    })
    await viewer.load(info.value.previewUrl)
    pageTotal.value = viewer.pageCount || pageTotal.value
    return
  }
  if (viewerKind.value === 'pptx') {
    const mod: any = await import('@silurus/ooxml/pptx')
    viewer = new mod.PptxScrollViewer(el, {
      gap: 26, enableTextSelection: true, background: 'transparent',
      pageShadow: '0 2px 10px rgba(0,0,0,.18)',
      onVisibleSlideChange: (i: number, total: number) => { pageNo.value = i + 1; pageTotal.value = total },
      onScaleChange: (s: number) => { scale.value = s },
      onError: (e: Error) => { error.value = e.message }
    })
    await viewer.load(info.value.previewUrl)
    pageTotal.value = viewer.slideCount || pageTotal.value
    return
  }
  if (viewerKind.value === 'xlsx') {
    const mod: any = await import('@silurus/ooxml/xlsx')
    viewer = new mod.XlsxViewer(el, { showZoomSlider: true })
    await viewer.load(info.value.previewUrl)
    return
  }
  throw new Error('该格式不支持浏览器内渲染')
}

async function renderText() {
  const r = await fetch(info.value.previewUrl)
  const text = new TextDecoder('utf-8').decode(await r.arrayBuffer())
  if (textBox.value) textBox.value.textContent = text
}

/* —— 工具栏动作 —— */
function zoomIn() { viewer?.zoomIn?.(); scale.value = viewer?.getScale?.() ?? scale.value }
function zoomOut() { viewer?.zoomOut?.(); scale.value = viewer?.getScale?.() ?? scale.value }
function fitWidth() { viewer?.fitWidth?.(); scale.value = viewer?.getScale?.() ?? scale.value }
function fitPage() { viewer?.fitPage?.(); scale.value = viewer?.getScale?.() ?? scale.value }
async function jumpToPage() {
  const n = Number(pageInput.value)
  if (!viewer || !n || n < 1 || (pageTotal.value && n > pageTotal.value)) return
  if (viewerKind.value === 'docx') await viewer.scrollToPage?.(n - 1)
  else if (viewerKind.value === 'pptx') await viewer.scrollToSlide?.(n - 1)
}
async function doFind(next = true) {
  if (!viewer || !canFind.value) return
  if (!findQuery.value) { viewer.clearFind?.(); findHits.value = null; return }
  const hits = await viewer.findText?.(findQuery.value)
  findHits.value = Array.isArray(hits) ? hits.length : 0
  if (!findHits.value) ElMessage.info('未找到匹配文本')
}
async function findStep(next: boolean) {
  if (!viewer) return
  const hit = next ? await viewer.findNext?.() : await viewer.findPrev?.()
  if (!hit) ElMessage.info('没有更多匹配')
}
function onKey(e: KeyboardEvent) {
  if (e.target instanceof HTMLInputElement) return
  if (!isPaged.value) return
  if (['PageDown'].includes(e.key)) { e.preventDefault(); jumpRelative(1) }
  if (['PageUp'].includes(e.key)) { e.preventDefault(); jumpRelative(-1) }
}
function jumpRelative(step: number) {
  if (!viewer) return
  const target = Math.min(Math.max(pageNo.value + step, 1), pageTotal.value || 1)
  pageInput.value = target
  jumpToPage()
}

async function loadPreview() {
  await destroyViewer()
  info.value = null
  error.value = ''
  preparing.value = ''
  scale.value = 1
  pageNo.value = 1
  pageTotal.value = 0
  if (!archiveId.value) { error.value = '缺少归档项 ID'; loading.value = false; return }
  loading.value = true
  try {
    info.value = await fetchPreviewInfo(archiveId.value)
    // 关键（现场 bug 2026-09-21）：预览容器在 `v-else-if="info"` 分支里，而 `v-if="loading"`
    // 的"正在准备预览…"会把它挡在 DOM 之外。mountOfficeViewer() 里 `host.value!` 于是拿到 null，
    // 构造查看器时抛 "Cannot read properties of null (reading 'tagName')"，
    // 页面表现：管理中心预览一直空白 + 弹"无法在线预览，已为你下载"。
    // 所以必须先关掉 loading 并等一次渲染，容器进 DOM 后再挂查看器。
    loading.value = false
    await nextTick()
    if (info.value.viewer === 'text') { await nextTick(); await renderText() }
    else if (['docx', 'xlsx', 'pptx'].includes(info.value.viewer)) {
      try { await mountOfficeViewer() }
      catch (e: any) {
        const msg = String(e?.message || e)
        if (e?.name === 'OoxmlResourceLimitError' || /resource limit exceeded/i.test(msg)) {
          ElMessage.warning('该文件超出浏览器渲染上限（Excel 约 25 万单元格），已改为下载'); download()
        } else if (await tryServerPdf()) { /* 降级到服务端 PDF */ }
        else { ElMessage.warning('无法在线预览，已为你下载：' + msg); download() }
      }
    } else if (info.value.viewer === 'download') {
      if (OFFICE_EXT.includes(ext.value) && await tryServerPdf()) { /* 服务端转 PDF */ }
      else { ElMessage.info(info.value.reason || '该格式不支持在线预览，已开始下载'); download() }
    }
  } catch (e: any) {
    error.value = e?.message || String(e)
  } finally {
    preparing.value = ''
    loading.value = false
  }
}

onMounted(() => {
  window.addEventListener('keydown', onKey)
  void loadPreview()
})

// 页内切换归档文件：重新加载（否则会一直显示上一个文件）
watch(() => route.params.archiveId, (v) => {
  archiveId.value = String(v || '')
  void loadPreview()
})
onUnmounted(async () => {
  window.removeEventListener('keydown', onKey)
  await destroyViewer()
})
</script>

<template>
  <div class="preview-page">
    <!-- 工具栏 -->
    <div style="display:flex;align-items:center;gap:10px;flex-wrap:wrap;padding:8px 10px;background:#fff;border:1px solid #ebeef5;border-radius:6px">
      <b style="font-size:15px">{{ fileName || '归档文件预览' }}</b>
      <el-tag size="small" type="info">只读</el-tag>
      <el-tag v-if="info" size="small">{{ fmtSize(info.fileLength) }}</el-tag>
      <el-tag v-if="info?.repaired" size="small" type="warning">修复预览</el-tag>

      <template v-if="isPaged">
        <el-divider direction="vertical" />
        <el-button size="small" @click="jumpRelative(-1)">上一页</el-button>
        <span style="font-size:13px;color:#606266">{{ pageNo }} / {{ pageTotal || '?' }}</span>
        <el-button size="small" @click="jumpRelative(1)">下一页</el-button>
        <el-input v-model="pageInput" size="small" style="width:76px" placeholder="跳页" @keyup.enter="jumpToPage" />
        <el-button size="small" @click="jumpToPage">跳</el-button>
      </template>

      <template v-if="canFind">
        <el-divider direction="vertical" />
        <el-input v-model="findQuery" size="small" style="width:180px" placeholder="在文档中查找"
          @keyup.enter="doFind(true)" clearable @clear="doFind(true)" />
        <el-button size="small" @click="doFind(true)">查找</el-button>
        <el-button size="small" @click="findStep(true)">下一个</el-button>
        <el-button size="small" @click="findStep(false)">上一个</el-button>
        <span v-if="findHits !== null" style="font-size:12px;color:#909399">命中 {{ findHits }}</span>
      </template>

      <span style="flex:1"></span>
      <template v-if="['docx', 'xlsx', 'pptx'].includes(viewerKind)">
        <el-button size="small" @click="zoomOut">−</el-button>
        <span style="font-size:12px;color:#606266;min-width:44px;text-align:center">{{ Math.round(scale * 100) }}%</span>
        <el-button size="small" @click="zoomIn">+</el-button>
        <el-button size="small" @click="fitWidth">适应宽度</el-button>
        <el-button size="small" @click="fitPage">适应页面</el-button>
      </template>
      <el-button v-if="info" size="small" type="primary" plain @click="download">下载</el-button>
    </div>

    <el-alert v-if="info?.repaired" type="warning" :closable="false" show-icon
      :title="info.repairNote || '当前为修复预览（原文件结构损坏，内容为抢救所得）'" style="margin-top:8px" />
    <el-alert v-else-if="info?.reason" type="info" :closable="false" show-icon :title="info.reason" style="margin-top:8px" />

    <div v-if="loading" style="padding:60px 0;text-align:center;color:#909399">正在准备预览…</div>
    <el-alert v-else-if="error" type="error" :closable="false" show-icon :title="'预览失败：' + error" />

    <template v-else-if="info">
      <div v-if="preparing" style="padding:6px 0;color:#909399;font-size:12px">{{ preparing }}</div>
      <!-- PDF：浏览器原生阅读器（Range 流式） -->
      <iframe v-if="viewerKind === 'pdf'" :src="info.previewUrl" class="preview-host"
        style="width:100%;border:1px solid #ebeef5;border-radius:6px"></iframe>
      <!-- 图片 -->
      <div v-else-if="viewerKind === 'image'" class="preview-host" style="text-align:center;overflow:auto">
        <img :src="info.previewUrl" style="max-width:100%;border:1px solid #ebeef5;border-radius:6px" />
      </div>
      <!-- 文本 -->
      <pre v-else-if="viewerKind === 'text'" ref="textBox" class="preview-host"
        style="overflow:auto;background:#fafafa;border:1px solid #ebeef5;border-radius:6px;padding:12px;font-size:13px;margin:0"></pre>
      <!-- 独立预览服务（DocPreview）：浏览器引擎不支持的格式（老版 Office 二进制等）由它渲染 -->
      <iframe v-else-if="viewerKind === 'docpreview' && info.sessionUrl" :src="info.sessionUrl" class="preview-host"
        style="width:100%;border:1px solid #ebeef5;border-radius:6px"></iframe>
      <!-- Word / PPT / Excel：官方同款滚动查看器（灰底 + 页阴影 + 连续滚动） -->
      <div v-else ref="host" class="preview-host"
        style="background:#f2f3f5;border:1px solid #ebeef5;border-radius:6px;overflow:auto"></div>
    </template>
  </div>
</template>

<style scoped>
/*
 * 预览页原来用 `height: calc(100vh - 190px)` 硬算尺寸，实测整页 958px > 可视 890px，
 * 浏览文档时页面还会跟着滚。改成弹性布局：工具栏/提示固定，查看器吃掉剩余高度，
 * 文档在自己的容器里滚动，整页不再出现滚动条。
 */
.preview-page { display: flex; flex-direction: column; height: 100%; min-height: 0; padding: 12px; box-sizing: border-box; gap: 8px; }
.preview-page > div:first-child { flex: 0 0 auto; }
.preview-host { flex: 1 1 auto; min-height: 0; }
</style>
