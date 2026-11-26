<script setup lang="ts">
/**
 * 页面外壳：页头卡片（标题/图标/副标题 + 右侧操作区）+ 内容插槽。
 * 与 #/archive 改造后的版式一致；页签请用 <el-tabs class="ps-tabs">，页签内部用 <div class="ps-pane">。
 *
 * fill：表格/图表为主的页面加 <PageShell fill>，整页做成一屏高，
 *       表格吃掉剩余高度、表头与分页器不离开首屏（见 page-shell.css 的 .ps-fill）。
 */
defineProps<{
  title: string
  icon?: string
  sub?: string
  fill?: boolean
}>()
</script>

<template>
  <div class="ps-page" :class="{ 'ps-fill': fill }">
    <div class="ps-head">
      <div>
        <div class="ps-head-title">
          <el-icon v-if="icon" class="ps-head-icon"><component :is="icon" /></el-icon>
          <span>{{ title }}</span>
        </div>
        <div v-if="$slots.sub || sub" class="ps-head-sub">
          <slot name="sub">{{ sub }}</slot>
        </div>
      </div>
      <div class="ps-head-actions">
        <slot name="actions" />
      </div>
    </div>
    <slot />
  </div>
</template>
