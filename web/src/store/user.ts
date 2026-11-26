import { defineStore } from 'pinia'
import { ref } from 'vue'

/**
 * 用户上下文（设计文档 15.1）。
 * 简化的内网身份；生产环境应对接 Windows 认证 / AD，由中心 API 返回当前用户。
 * 这里支持本地切换角色用于演示与验收：SystemAdmin / Operator / DBA / SPAdmin / Viewer。
 */
export const useUserStore = defineStore('user', () => {
  const actor = ref<string>(localStorage.getItem('spm.actor') || 'domain\\sp.admin')
  const role = ref<string>(localStorage.getItem('spm.role') || 'SystemAdmin')

  function setIdentity(newActor: string, newRole: string) {
    actor.value = newActor
    role.value = newRole
    localStorage.setItem('spm.actor', newActor)
    localStorage.setItem('spm.role', newRole)
  }

  return { actor, role, setIdentity }
})
