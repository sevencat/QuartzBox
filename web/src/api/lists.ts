import type { JobSummary, Paged, TriggerSummary } from './types'
import { api, query } from './client'

/**
 * 列表页共用的服务端分页状态。
 *
 * 约定：筛选条件变化时回到第 1 页；翻页只改页码。
 * 这样前端不会出现「改筛选后停在一个不存在的页」。
 */
export interface ListState {
  page: number
  pageSize: number
  group: string | null
  name: string
  match: 'equals' | 'starts' | 'contains' | 'ends'
  desc: boolean
}

export function createListState(): ListState {
  return {
    page: 1,
    pageSize: 25,
    group: null,
    name: '',
    match: 'contains',
    desc: false,
  }
}

export const matchOptions = [
  { label: '包含', value: 'contains' },
  { label: '等于', value: 'equals' },
  { label: '开头是', value: 'starts' },
  { label: '结尾是', value: 'ends' },
] as const

/** 把列表状态拼成查询串参数。 */
export function listParams(state: ListState): Record<string, string | number | boolean | null> {
  return {
    page: state.page,
    pageSize: state.pageSize,
    group: state.group,
    name: state.name || null,
    match: state.match,
    desc: state.desc,
  }
}

/** 任务列表。 */
export function loadJobs(state: ListState, signal?: AbortSignal): Promise<Paged<JobSummary>> {
  return api.get<Paged<JobSummary>>('jobs' + query(listParams(state)), signal)
}

/** 触发器列表；<paramref name="stateFilter"/> 只取某个 TriggerState。 */
export function loadTriggers(
  state: ListState,
  stateFilter?: string | null,
  signal?: AbortSignal,
): Promise<Paged<TriggerSummary> & { stateCounts: Record<string, number> }> {
  return api.get<Paged<TriggerSummary> & { stateCounts: Record<string, number> }>(
    'triggers' + query({ ...listParams(state), state: stateFilter ?? null }),
    signal,
  )
}
