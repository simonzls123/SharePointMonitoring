import { ref, onMounted, onUnmounted, watch } from 'vue'

/**
 * 看板自动刷新（对标 Grafana/NOC 大屏）。
 * - 默认关闭，可选 30s/60s 周期
 * - 页面切到后台（visibilitychange）时暂停，回到前台立即刷新一次
 * - 组件卸载自动清理定时器
 */
export function useAutoRefresh(load: () => void | Promise<void>, defaultSeconds = 0) {
  const intervalSeconds = ref<number>(defaultSeconds)
  let timer: ReturnType<typeof setInterval> | null = null

  function clear() {
    if (timer) { clearInterval(timer); timer = null }
  }

  function start() {
    clear()
    if (intervalSeconds.value > 0)
      timer = setInterval(() => { if (!document.hidden) load() }, intervalSeconds.value * 1000)
  }

  function onVisibility() {
    if (!document.hidden && intervalSeconds.value > 0) load()
  }

  watch(intervalSeconds, start)

  onMounted(() => {
    start()
    document.addEventListener('visibilitychange', onVisibility)
  })
  onUnmounted(() => {
    clear()
    document.removeEventListener('visibilitychange', onVisibility)
  })

  return { intervalSeconds }
}
