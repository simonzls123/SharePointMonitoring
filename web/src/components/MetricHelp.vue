<script setup lang="ts">
defineProps<{
  label: string
  help: string
}>()
</script>

<template>
  <el-tooltip :content="help" placement="top" :show-after="150">
    <span class="metric-help">
      {{ label }}
      <el-icon><QuestionFilled /></el-icon>
    </span>
  </el-tooltip>
</template>

<style scoped>
.metric-help {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  border-bottom: 1px dashed #b8c0ca;
  color: inherit;
  line-height: 1.25;
}

.metric-help .el-icon {
  color: #909399;
  font-size: 13px;
}
</style>
