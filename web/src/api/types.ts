/** 后端返回的 DTO 形状（与 src/QuartzBox/Dashboard/Api 保持一致）。 */

export interface HistoryMetrics {
  bufferCapacity: number
  enqueued: number
  dropped: number
  flushed: number
  failed: number
}

export interface Meta {
  title: string
  pathBase: string
  version: string
  schedulerName?: string
  instanceId?: string
  isStarted?: boolean
  readOnly: boolean
  historyEnabled: boolean
  history?: HistoryMetrics | null
  serverTimeUtc: string
}

export interface TriggerStateHistogram {
  normal: number
  paused: number
  blocked: number
  error: number
  complete: number
  truncated: boolean
}

export interface HourlyExecutionCount {
  hourUtc: string
  succeeded: number
  failed: number
}

export interface AttentionItem {
  kind: string
  severity: string
  subject: string
  message: string
}

export interface Overview {
  schedulerName: string
  instanceId: string
  started: boolean
  standby: boolean
  shutdown: boolean
  persistentStore: boolean
  clustered: boolean
  version: string
  runningSinceUtc?: string | null
  jobsExecuted: number
  jobCount: number
  triggerCount: number
  runningCount: number
  readOnly: boolean
  triggerStates: TriggerStateHistogram
  last24Hours: HourlyExecutionCount[]
  needsAttention: AttentionItem[]
  history?: HistoryMetrics | null
}

export interface PauseReason {
  reason?: string | null
  user: string
  timestampUtc: string
}

export interface TriggerSummary {
  name: string
  group: string
  jobName: string
  jobGroup: string
  triggerType: string
  schedule: string
  cronExpression?: string | null
  state: string
  startTimeUtc: string
  endTimeUtc?: string | null
  nextFireTimeUtc?: string | null
  previousFireTimeUtc?: string | null
  finalFireTimeUtc?: string | null
  priority: number
  calendarName?: string | null
  misfireInstruction: number
  description?: string | null
  pauseReason?: PauseReason | null
}

export interface JobSummary {
  name: string
  group: string
  description?: string | null
  jobType: string
  durable: boolean
  concurrentExecutionDisallowed: boolean
  persistJobDataAfterExecution: boolean
  requestsRecovery: boolean
  triggerCount: number
  nextFireTimeUtc?: string | null
}

export interface JobDetail extends Omit<JobSummary, 'triggerCount' | 'nextFireTimeUtc'> {
  jobDataMap: Record<string, string>
  triggers: TriggerSummary[]
  pauseReason?: PauseReason | null
}

export interface Paged<T> {
  items: T[]
  totalCount: number
  page: number
  pageSize: number
  totalPages: number
}

/** ProblemDetails（后端统一错误体）。 */
export interface ProblemDetails {
  type?: string
  title?: string
  detail?: string
  status?: number
}
