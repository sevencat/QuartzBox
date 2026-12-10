import { ref, watch } from 'vue'
import { useQuasar } from 'quasar'

const STORAGE_KEY = 'quartzbox-theme'

export type ThemeMode = 'auto' | 'light' | 'dark'

/** 主题切换：选择记在 localStorage，和 Quartz 4 一样支持“跟随系统”。 */
export function useTheme() {
  const $q = useQuasar()
  const stored = localStorage.getItem(STORAGE_KEY)
  const mode = ref<ThemeMode>(stored === 'light' || stored === 'dark' ? stored : 'auto')

  watch(
    mode,
    (value) => {
      localStorage.setItem(STORAGE_KEY, value)
      $q.dark.set(value === 'dark' ? true : value === 'light' ? false : 'auto')
    },
    { immediate: true },
  )

  return mode
}
