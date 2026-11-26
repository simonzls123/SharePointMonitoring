<script setup lang="ts">
import { ref } from 'vue'
import { useUserStore } from '@/store/user'

const user = useUserStore()
const navs = [
  { path: '/overview', name: '运维总览', icon: 'Odometer' },
  { path: '/sites', name: 'Site 决策中心', icon: 'OfficeBuilding' },
  { path: '/iis', name: 'IIS / API 分析', icon: 'Lightning' },
  { path: '/traffic', name: '访问与工具行为', icon: 'DataAnalysis' },
  { path: '/server-health', name: '性能与错误', icon: 'Monitor' },
  { path: '/capacity', name: '容量驾驶舱', icon: 'TrendCharts' },
  { path: '/process-activity', name: '进程活动', icon: 'Cpu' },
  { path: '/load-tests', name: '压测中心', icon: 'DataAnalysis' },
  { path: '/availability', name: '可用性探针', icon: 'Connection' },
  { path: '/sql', name: 'SQL 压力', icon: 'Coin' },
  { path: '/alerts', name: '预警中心', icon: 'Warning' },
  { path: '/rules', name: '规则配置', icon: 'Setting' },
  { path: '/notification', name: '通知设置', icon: 'Message' },
  { path: '/agents', name: 'Agent 管理', icon: 'Connection' },
  { path: '/archive', name: '归档与还原', icon: 'FolderOpened' },
  { path: '/user-audit', name: '用户操作审计', icon: 'View' },
  { path: '/reports', name: '报表中心', icon: 'Document' }
]
const collapse = ref(false)
const roleOptions = ['SystemAdmin', 'Operator', 'DBA', 'SPAdmin', 'Viewer']
function changeRole(v: string) { user.setIdentity(user.actor, v) }
</script>

<template>
  <el-container style="height: 100vh">
    <el-aside :width="collapse ? '64px' : '220px'" style="background: #001529">
      <div class="logo">
        <span v-if="!collapse">SharePoint 监测</span>
        <span v-else>SP</span>
      </div>
      <el-menu :collapse="collapse" :default-active="$route.path" router background-color="#001529" text-color="#cfd8dc" active-text-color="#ffffff">
        <el-menu-item v-for="n in navs" :key="n.path" :index="n.path">
          <el-icon><component :is="n.icon" /></el-icon>
          <template #title>{{ n.name }}</template>
        </el-menu-item>
      </el-menu>
    </el-aside>

    <el-container>
      <el-header style="background:#fff;border-bottom:1px solid #eee;display:flex;align-items:center;justify-content:space-between">
        <div style="display:flex;align-items:center;gap:12px">
          <el-button text @click="collapse = !collapse">
            <el-icon><Fold v-if="!collapse" /><Expand v-else /></el-icon>
          </el-button>
          <span style="font-size:16px;font-weight:600">{{ $route.meta?.title ?? 'SharePoint 监测' }}</span>
        </div>
        <div style="display:flex;align-items:center;gap:12px">
          <el-tag>当前用户：{{ user.actor }}</el-tag>
          <el-select :model-value="user.role" @change="changeRole" style="width:130px" size="small">
            <el-option v-for="r in roleOptions" :key="r" :label="r" :value="r" />
          </el-select>
        </div>
      </el-header>
      <el-main style="background:#f4f6f8">
        <router-view />
      </el-main>
    </el-container>
  </el-container>
</template>

<style>
html, body, #app { height: 100%; margin: 0; }
.logo { color: #fff; height: 56px; line-height: 56px; text-align: center; font-weight: 700; letter-spacing: 1px; }
</style>
