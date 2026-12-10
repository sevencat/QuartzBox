import {
  mdiAlertCircleOutline,
  mdiAlertOutline,
  mdiCheckCircleOutline,
  mdiCloseCircleOutline,
  mdiHelpCircleOutline,
  mdiInformationOutline,
  mdiPauseCircleOutline,
  mdiProgressClock,
  mdiTimerOff,
} from '@mdi/js'

import { zhCN } from '@/i18n/zh-CN'

/** 视觉级别：与诊断检查的 level 一一对应，也用于列表里的状态强调。 */
export type Level = 'ok' | 'info' | 'warn' | 'block' | 'unknown'

/** 级别的图标（@mdi/js 的 SVG path，不用图标字体）。 */
export function levelIcon(level: Level | string): string {
  switch (level) {
    case 'ok':
      return mdiCheckCircleOutline
    case 'info':
      return mdiInformationOutline
    case 'warn':
      return mdiAlertOutline
    case 'block':
      return mdiCloseCircleOutline
    default:
      return mdiHelpCircleOutline
  }
}

/** 级别的 CSS 类（定义在 styles/quartzbox.scss）。 */
export function levelClass(level: Level | string): string {
  switch (level) {
    case 'ok':
      return 'qb-level-ok'
    case 'info':
      return 'qb-level-info'
    case 'warn':
      return 'qb-level-warn'
    case 'block':
      return 'qb-level-block'
    default:
      return 'qb-level-unknown'
  }
}

/** Quasar 颜色名，用于 QBadge / QLinearProgress。 */
export function levelColor(level: Level | string): string {
  switch (level) {
    case 'ok':
      return 'positive'
    case 'info':
      return 'info'
    case 'warn':
      return 'orange-8'
    case 'block':
      return 'negative'
    default:
      return 'grey-6'
  }
}

/**
 * 触发器状态 → 语义级别与本地化标签。
 * 状态值来自后端 `TriggerState.ToString()`（Normal / Paused / Blocked / Error / Complete）。
 */
export function triggerStateMeta(state: string): { level: Level; label: string } {
  switch (state) {
    case 'Normal':
      return { level: 'ok', label: zhCN.states.normal }
    case 'Paused':
      return { level: 'warn', label: zhCN.states.paused }
    case 'Blocked':
      return { level: 'warn', label: zhCN.states.blocked }
    case 'Error':
      return { level: 'block', label: zhCN.states.error }
    case 'Complete':
      return { level: 'unknown', label: zhCN.states.complete }
    default:
      return { level: 'unknown', label: state }
  }
}

/** 执行状态 → 语义级别与本地化标签。 */
export function executionStatusMeta(status: string): { level: Level; label: string } {
  switch (status.toLowerCase()) {
    case 'running':
      return { level: 'info', label: zhCN.states.running }
    case 'succeeded':
      return { level: 'ok', label: zhCN.states.succeeded }
    case 'failed':
      return { level: 'block', label: zhCN.states.failed }
    case 'cancelled':
      return { level: 'warn', label: zhCN.states.cancelled }
    case 'vetoed':
      return { level: 'warn', label: zhCN.states.vetoed }
    case 'misfired':
      return { level: 'warn', label: zhCN.states.misfired }
    default:
      return { level: 'unknown', label: status }
  }
}

/** 执行状态对应的图标，供表格行首使用。 */
export function executionStatusIcon(status: string): string {
  switch (status.toLowerCase()) {
    case 'running':
      return mdiProgressClock
    case 'succeeded':
      return mdiCheckCircleOutline
    case 'failed':
      return mdiAlertCircleOutline
    case 'cancelled':
      return mdiCloseCircleOutline
    case 'vetoed':
      return mdiPauseCircleOutline
    case 'misfired':
      return mdiTimerOff
    default:
      return mdiHelpCircleOutline
  }
}
