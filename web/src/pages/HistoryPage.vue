<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.history }}</div>
      <q-space />
      <span v-if="stale" class="text-caption text-orange-8">{{ zhCN.app.stale }}</span>
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

    <q-banner v-if="disabled" class="bg-amber-1 text-amber-10 q-mb-md" dense>
      <template #avatar>
        <q-icon :name="mdiInformationOutline" color="amber-9" />
      </template>
      {{ zhCN.history.disabled }}
    </q-banner>

    <template v-else>
      <div class="row q-col-gutter-md q-mb-md">
        <div v-for="card in statCards" :key="card.label" class="col-6 col-md-2">
          <q-card flat bordered>
            <q-card-section class="q-py-sm">
              <div class="text-caption qb-muted">{{ card.label }}</div>
              <div class="text-h6 qb-mono">{{ card.value }}</div>
            </q-card-section>
          </q-card>
        </div>
      </div>

      <q-card flat bordered class="q-mb-md">
        <q-card-section class="q-py-sm">
          <div class="row q-col-gutter-sm items-center">
            <div class="col-12 col-sm-4 col-md-3">
              <q-input
                v-model="text"
                dense
                outlined
                clearable
                :label="zhCN.history.job"
                :debounce="300"
                @update:model-value="onFilterChange"
              >
                <template #prepend>
                  <q-icon :name="mdiMagnify" size="18px" />
                </template>
              </q-input>
            </div>

            <div class="col-12 col-sm-4 col-md-3">
              <q-toggle v-model="onlyFailed" dense :label="zhCN.history.onlyFailed" @update:model-value="onFilterChange" />
            </div>

            <div class="col-12 col-md-auto">
              <div class="q-gutter-xs">
                <q-chip
                  v-for="chip in statusChips"
                  :key="chip.value ?? 'all'"
                  clickable
                  :color="status === chip.value ? 'primary' : undefined"
                  :text-color="status === chip.value ? 'white' : undefined"
                  dense
                  :label="`${chip.label} (${chip.count})`"
                  @click="selectStatus(chip.value)"
                />
              </div>
            </div>
          </div>
        </q-card-section>
      </q-card>

      <q-banner v-if="error" class="bg-red-1 text-red-9 q-mb-md" dense>
        <template #avatar>
          <q-icon :name="mdiAlertCircleOutline" color="red-8" />
        </template>
        {{ error }}
        <template #action>
          <q-btn flat dense no-caps :label="zhCN.app.retry" @click="reload" />
        </template>
      </q-banner>

      <q-table
        :rows="rows"
        :columns="columns"
        row-key="id"
        :loading="loading"
        :rows-per-page-options="[0]"
        :pagination="{ page: page, rowsPerPage: 0 }"
        :no-data-label="zhCN.history.empty"
        dense
        flat
        bordered
        @request="onRequest"
      >
        <template #body-cell-status="props">
          <q-td :props="props">
            <div class="row items-center no-wrap q-gutter-xs">
              <q-icon
                :name="executionStatusIcon(props.row.status)"
                :class="levelClass(executionStatusMeta(props.row.status).level)"
                size="16px"
              />
              <span class="text-caption">{{ executionStatusMeta(props.row.status).label }}</span>
            </div>
          </q-td>
        </template>

        <template #body-cell-job="props">
          <q-td :props="props">
            <div class="qb-mono">{{ props.row.jobName }}</div>
            <div class="text-caption qb-muted">{{ props.row.jobGroup }}</div>
          </q-td>
        </template>

        <template #body-cell-trigger="props">
          <q-td :props="props">
            <span v-if="props.row.triggerName" class="qb-mono text-caption">
              {{ props.row.triggerGroup }}.{{ props.row.triggerName }}
            </span>
            <span v-else class="qb-muted">—</span>
          </q-td>
        </template>

        <template #body-cell-started="props">
          <q-td :props="props">
            <span class="qb-mono text-caption">{{ formatDateTime(props.row.startedAtUtc) }}</span>
          </q-td>
        </template>

        <template #body-cell-duration="props">
          <q-td :props="props">
            <span class="qb-mono text-caption">{{ formatMilliseconds(props.row.durationMs) }}</span>
          </q-td>
        </template>

        <template #body-cell-actions="props">
          <q-td :props="props">
            <q-btn flat dense round :icon="mdiChevronRight" :aria-label="zhCN.history.result" @click.stop="openDetail(props.row)" />
          </q-td>
        </template>

        <template #bottom>
          <div class="row full-width items-center q-py-sm">
            <div class="text-caption qb-muted">
              {{ zhCN.history.totalCount }} {{ total }} · {{ zhCN.history.page }} {{ page }}/{{ totalPages }}
            </div>
            <q-space />
            <q-btn
              flat
              dense
              no-caps
              :icon="mdiChevronLeft"
              :aria-label="zhCN.history.prev"
              :disable="page <= 1"
              @click="goPage(page - 1)"
            />
            <q-btn
              flat
              dense
              no-caps
              :icon="mdiChevronRight"
              :aria-label="zhCN.history.next"
              :disable="page >= totalPages"
              @click="goPage(page + 1)"
            />
          </div>
        </template>
      </q-table>
    </template>

    <q-drawer v-model="detailOpen" side="right" bordered :width="480" overlay>
      <div v-if="detail" class="q-pa-md">
        <div class="row items-center q-mb-md">
          <div>
            <div class="text-subtitle1 text-weight-medium qb-mono">
              {{ detail.jobGroup }}.{{ detail.jobName }}
            </div>
            <div class="text-caption qb-muted">
              {{ executionStatusMeta(String(detail.status)).label }} ·
              {{ formatDateTime(String(detail.startedAtUtc)) }}
            </div>
          </div>
          <q-space />
          <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="detailOpen = false" />
        </div>

        <q-list dense bordered class="qb-rounded q-mb-md">
          <q-item>
            <q-item-section>
              <q-item-label caption>FireInstanceId</q-item-label>
              <q-item-label class="qb-mono text-caption">{{ detail.id }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="detail.durationMs !== null && detail.durationMs !== undefined">
            <q-item-section>
              <q-item-label caption>{{ zhCN.history.duration }}</q-item-label>
              <q-item-label class="qb-mono">{{ formatMilliseconds(Number(detail.durationMs)) }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="detail.result">
            <q-item-section>
              <q-item-label caption>{{ zhCN.history.result }}</q-item-label>
              <q-item-label class="qb-mono text-caption">{{ detail.result }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>

        <template v-if="detail.exceptionMessage">
          <div class="row items-center q-mb-xs">
            <div class="text-caption qb-muted">{{ zhCN.history.exception }}</div>
            <q-space />
            <q-btn flat dense no-caps :label="zhCN.app.copy" @click="copyStack" />
          </div>
          <div class="text-body2 text-negative qb-mono q-mb-xs">{{ detail.exceptionType }}</div>
          <div class="text-body2 q-mb-sm">{{ detail.exceptionMessage }}</div>
          <pre v-if="detail.exceptionStackTrace" class="qb-stack">{{ detail.exceptionStackTrace }}</pre>
        </template>
      </div>
    </q-drawer>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useQuasar } from 'quasar'
import type { QTableColumn } from 'quasar'
import {
  mdiAlertCircleOutline,
  mdiChevronLeft,
  mdiChevronRight,
  mdiClose,
  mdiInformationOutline,
  mdiMagnify,
  mdiRefresh,
} from '@mdi/js'

import { api, query } from '@/api/client'
import type { Meta, Paged } from '@/api/types'
import { formatDateTime, formatMilliseconds } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { executionStatusIcon, executionStatusMeta, levelClass } from '@/theme/status'

interface ExecutionRow {
  id: string
  jobName: string
  jobGroup: string
  jobType?: string | null
  triggerName?: string | null
  triggerGroup?: string | null
  status: string
  startedAtUtc: string
  finishedAtUtc?: string | null
  durationMs?: number | null
  exceptionType?: string | null
  exceptionMessage?: string | null
}

interface StatsPayload {
  supported: boolean
  total?: number
  succeeded?: number
  failed?: number
  averageDurationMs?: number | null
  p95DurationMs?: number | null
  lastSucceededAtUtc?: string | null
  lastFailedAtUtc?: string | null
  consecutiveFailures?: number
}

const $q = useQuasar()

const disabled = ref(false)
const rows = ref<ExecutionRow[]>([])
const total = ref(0)
const totalPages = ref(1)
const page = ref(1)
const pageSize = 50
const text = ref('')
const onlyFailed = ref(false)
const status = ref<string | null>(null)
const counts = ref<Record<string, number>>({})
const stats = ref<StatsPayload | null>(null)
const loading = ref(false)
const error = ref<string | null>(null)
const updatedAt = ref<Date | null>(null)
const stale = ref(false)

const detailOpen = ref(false)
const detail = ref<Record<string, unknown> | null>(null)

const columns: QTableColumn<ExecutionRow>[] = [
  { name: 'status', label: '状态', field: 'status', align: 'left' },
  { name: 'job', label: '任务', field: 'jobName', align: 'left' },
  { name: 'trigger', label: '触发器', field: 'triggerName', align: 'left' },
  { name: 'started', label: '开始时间', field: 'startedAtUtc', align: 'left' },
  { name: 'duration', label: '耗时', field: 'durationMs', align: 'right' },
  { name: 'actions', label: '', field: 'id', align: 'right' },
]

const statusChips = computed(() => [
  { label: zhCN.history.all, value: null as string | null, count: total.value },
  { label: zhCN.states.running, value: 'Running', count: counts.value['Running'] ?? 0 },
  { label: zhCN.states.succeeded, value: 'Succeeded', count: counts.value['Succeeded'] ?? 0 },
  { label: zhCN.states.failed, value: 'Failed', count: counts.value['Failed'] ?? 0 },
  { label: zhCN.states.cancelled, value: 'Cancelled', count: counts.value['Cancelled'] ?? 0 },
])

const statCards = computed(() => {
  const value = stats.value

  return [
    { label: zhCN.history.total, value: value?.total ?? 0 },
    { label: zhCN.history.succeeded, value: value?.succeeded ?? 0 },
    { label: zhCN.history.failed, value: value?.failed ?? 0 },
    { label: zhCN.history.average, value: formatMilliseconds(value?.averageDurationMs ?? null) },
    { label: zhCN.history.p95, value: formatMilliseconds(value?.p95DurationMs ?? null) },
    { label: zhCN.history.consecutive, value: value?.consecutiveFailures ?? 0 },
  ]
})

async function reload(): Promise<void> {
  loading.value = true

  try {
    const params = query({
      page: page.value,
      pageSize,
      name: text.value || null,
      onlyFailed: onlyFailed.value || null,
      status: status.value,
    })

    const result = await api.get<Paged<ExecutionRow> & { enabled: boolean; stateCounts: Record<string, number> }>(
      'executions' + params,
    )

    disabled.value = !result.enabled
    rows.value = result.items
    total.value = result.totalCount
    totalPages.value = Math.max(1, result.totalPages)
    counts.value = result.stateCounts ?? {}
    error.value = null
    stale.value = false
    updatedAt.value = new Date()

    const statistics = await api.get<StatsPayload>('executions/stats' + query({ name: text.value || null }))
    stats.value = statistics.supported ? statistics : null
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
    stale.value = rows.value.length > 0
  } finally {
    loading.value = false
  }
}

function onFilterChange(): void {
  page.value = 1
  void reload()
}

function selectStatus(value: string | null): void {
  status.value = status.value === value ? null : value
  page.value = 1
  void reload()
}

function goPage(target: number): void {
  page.value = Math.max(1, Math.min(target, totalPages.value))
  void reload()
}

function onRequest(request: { pagination: { page: number } }): void {
  goPage(request.pagination.page)
}

async function openDetail(row: ExecutionRow): Promise<void> {
  detailOpen.value = true
  detail.value = null

  try {
    detail.value = (await api.get<Record<string, unknown>>(`executions/${encodeURIComponent(row.id)}`)) as Record<
      string,
      unknown
    >
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
    detailOpen.value = false
  }
}

async function copyStack(): Promise<void> {
  const stack = String(detail.value?.exceptionStackTrace ?? '')

  try {
    await navigator.clipboard.writeText(stack)
    $q.notify({ type: 'positive', message: zhCN.app.copied })
  } catch {
    $q.notify({ type: 'negative', message: zhCN.app.error })
  }
}

onMounted(async () => {
  // 先看 meta：历史关闭时不必发一堆必然为空的查询。
  const meta = await api.get<Meta>('meta').catch(() => null)
  disabled.value = meta?.historyEnabled === false

  if (!disabled.value) {
    await reload()
  }
})
</script>

<style lang="scss" scoped>
.qb-stack {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 0.75rem;
  line-height: 1.5;
  white-space: pre-wrap;
  word-break: break-word;
  background: rgba(0, 0, 0, 0.04);
  padding: 12px;
  border-radius: 4px;
  max-height: 320px;
  overflow: auto;
  margin: 0;
}

.body--dark .qb-stack {
  background: rgba(255, 255, 255, 0.06);
}
</style>
