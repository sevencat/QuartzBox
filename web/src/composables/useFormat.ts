/**
 * 时间与时长格式化。
 *
 * 约定：后端一律返回 UTC，界面按浏览器本地时区显示；
 * 绝对时间用 `toLocaleString`，相对时长用紧凑写法（1h 20m / 45s）。
 */

/** 完整日期时间，例如 `2026/12/11 10:05:03`。 */
export function formatDateTime(value: string | Date): string {
  return new Date(value).toLocaleString()
}

/** 只到分钟，用于表格里的「下次触发」等列。 */
export function formatClock(value: string | Date): string {
  return new Date(value).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })
}

/** 小时分组的标题：今天只显示时间，其他日期带上日期。 */
export function formatHour(value: string | Date): string {
  const date = new Date(value)
  const now = new Date()
  const clock = date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })

  return date.toDateString() === now.toDateString() ? clock : `${date.toLocaleDateString()} ${clock}`
}

/** 紧凑时长，例如 `45s` / `12m` / `3h 20m` / `2d 4h`。 */
export function formatDuration(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) {
    return '—'
  }

  if (seconds < 60) {
    return `${Math.round(seconds)}s`
  }

  const minutes = Math.floor(seconds / 60)

  if (minutes < 60) {
    return `${minutes}m`
  }

  const hours = Math.floor(minutes / 60)
  const restMinutes = minutes % 60

  if (hours < 24) {
    return restMinutes === 0 ? `${hours}h` : `${hours}h ${restMinutes}m`
  }

  const days = Math.floor(hours / 24)
  const restHours = hours % 24
  return restHours === 0 ? `${days}d` : `${days}d ${restHours}h`
}

/** 毫秒耗时（执行历史里的 durationMs），null 返回破折号。 */
export function formatMilliseconds(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return '—'
  }

  return value < 1000 ? `${Math.round(value)}ms` : `${(value / 1000).toFixed(2)}s`
}

/** 进度百分比，例如 `45%`；越界值与非法值会被夹紧。 */
export function formatPercent(value: number | null | undefined): string {
  if (value === null || value === undefined || !Number.isFinite(value)) {
    return '0%'
  }

  return `${Math.round(Math.min(100, Math.max(0, value)))}%`
}
