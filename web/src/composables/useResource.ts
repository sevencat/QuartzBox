import { onBeforeUnmount, onMounted, ref } from 'vue'

import { api } from '@/api/client'

/**
 * 拉取一个只读资源，可选定时刷新。
 *
 * 刷新策略（与 Quartz 4 Dashboard 一致）：标签页隐藏时停表，重新可见时立刻读一次；
 * 刷新失败保留上次数据并标记 `stale`，只有从未成功过才显示错误。
 */
export function useResource<T>(
  path: () => string,
  options: { intervalMs?: number; immediate?: boolean } = {},
) {
  const data = ref<T | null>(null)
  const error = ref<string | null>(null)
  const loading = ref(false)
  const stale = ref(false)
  const updatedAt = ref<Date | null>(null)

  let timer: number | undefined
  let controller: AbortController | undefined
  let disposed = false

  async function reload(): Promise<void> {
    if (disposed) {
      return
    }

    controller?.abort()
    controller = new AbortController()
    loading.value = data.value === null

    try {
      const result = await api.get<T>(path(), controller.signal)
      data.value = result
      error.value = null
      stale.value = false
      updatedAt.value = new Date()
    } catch (exception) {
      if (disposed || (exception instanceof DOMException && exception.name === 'AbortError')) {
        return
      }

      const message = exception instanceof Error ? exception.message : String(exception)
      error.value = message
      stale.value = data.value !== null
    } finally {
      loading.value = false
    }
  }

  function startTimer(): void {
    if (!options.intervalMs) {
      return
    }

    stopTimer()
    timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') {
        void reload()
      }
    }, options.intervalMs)
  }

  function stopTimer(): void {
    if (timer !== undefined) {
      window.clearInterval(timer)
      timer = undefined
    }
  }

  function onVisibilityChange(): void {
    if (document.visibilityState === 'visible') {
      void reload()
    }
  }

  onMounted(() => {
    if (options.immediate !== false) {
      void reload()
    }

    startTimer()
    document.addEventListener('visibilitychange', onVisibilityChange)
  })

  onBeforeUnmount(() => {
    disposed = true
    controller?.abort()
    stopTimer()
    document.removeEventListener('visibilitychange', onVisibilityChange)
  })

  return { data, error, loading, stale, updatedAt, reload }
}
