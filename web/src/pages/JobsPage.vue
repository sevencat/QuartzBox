<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.jobs }}</div>
      <q-space />
      <span v-if="stale" class="text-caption text-orange-8">{{ zhCN.app.stale }}</span>
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn
        v-if="canCreate"
        unelevated
        dense
        no-caps
        color="primary"
        :icon="mdiPlus"
        :label="zhCN.createJob.title"
        :disable="readOnly"
        @click="createOpen = true"
      />
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

    <CreateJobDialog v-model="createOpen" :types="jobTypes" @created="onCreated" />

    <q-card flat bordered class="q-mb-md" :class="{ 'qb-row-selected': selected.length > 0 }">
      <q-card-section class="q-py-sm">
        <div class="row q-col-gutter-sm items-center">
          <div class="col-12 col-sm-4 col-md-3">
            <q-input
              v-model="state.name"
              dense
              outlined
              clearable
              :label="zhCN.jobs.nameFilter"
              :debounce="300"
              @update:model-value="onFilterChange"
            >
              <template #prepend>
                <q-icon :name="mdiMagnify" size="18px" />
              </template>
            </q-input>
          </div>

          <div class="col-6 col-sm-3 col-md-2">
            <q-select
              v-model="state.match"
              :options="matchOptions"
              dense
              outlined
              emit-value
              map-options
              :label="zhCN.jobs.match"
              @update:model-value="onFilterChange"
            />
          </div>

          <div class="col-6 col-sm-3 col-md-2">
            <q-select
              v-model="state.group"
              :options="groupOptions"
              dense
              outlined
              emit-value
              map-options
              clearable
              :label="zhCN.jobs.group"
              @update:model-value="onFilterChange"
            />
          </div>

          <div class="col-12 col-md-auto">
            <q-toggle
              v-model="state.desc"
              dense
              :label="zhCN.jobs.descending"
              @update:model-value="onFilterChange"
            />
          </div>

          <q-space />

          <div v-if="selected.length > 0" class="col-auto row q-gutter-xs items-center">
            <span class="text-caption">{{ zhCN.jobs.selected }} {{ selected.length }}</span>
            <q-btn flat dense no-caps :label="zhCN.jobs.pause" :loading="acting" @click="bulk('pause')" />
            <q-btn flat dense no-caps :label="zhCN.jobs.resume" :loading="acting" @click="bulk('resume')" />
            <q-btn flat dense no-caps :label="zhCN.jobs.trigger" :loading="acting" @click="bulk('trigger')" />
            <q-btn flat dense no-caps color="negative" :label="zhCN.jobs.delete" :loading="acting" @click="confirmBulkDelete" />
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
      v-model:selected="selected"
      :rows="rows"
      :columns="columns"
      row-key="key"
      :loading="loading"
      :rows-per-page-options="[0]"
      :pagination="{ page: state.page, rowsPerPage: 0 }"
      :no-data-label="zhCN.app.empty"
      selection="multiple"
      dense
      flat
      bordered
      binary-state-sort
      @request="onRequest"
      @row-click="(_, row) => openDetail(row)"
    >
      <template #body-cell-job="props">
        <q-td :props="props">
          <div class="qb-mono">{{ props.row.name }}</div>
          <div class="text-caption qb-muted">{{ props.row.group }}</div>
        </q-td>
      </template>

      <template #body-cell-type="props">
        <q-td :props="props">
          <div class="qb-mono text-caption">{{ shortType(props.row.jobType) }}</div>
          <div v-if="flags(props.row).length > 0" class="q-gutter-xs q-mt-xs">
            <q-chip v-for="flag in flags(props.row)" :key="flag" dense size="sm">{{ flag }}</q-chip>
          </div>
        </q-td>
      </template>

      <template #body-cell-next="props">
        <q-td :props="props">
          <span v-if="props.row.nextFireTimeUtc" class="qb-mono">{{ formatDateTime(props.row.nextFireTimeUtc) }}</span>
          <span v-else class="qb-muted">{{ zhCN.jobs.never }}</span>
        </q-td>
      </template>

      <template #body-cell-actions="props">
        <q-td :props="props">
          <q-btn flat dense round :icon="mdiChevronRight" :aria-label="zhCN.jobs.detail" @click.stop="openDetail(props.row)" />
        </q-td>
      </template>

      <template #bottom>
        <div class="row full-width items-center q-py-sm">
          <div class="text-caption qb-muted">
            {{ zhCN.jobs.total }} {{ total }} · {{ zhCN.jobs.page }} {{ state.page }}/{{ totalPages }}
          </div>
          <q-space />
          <q-btn
            flat
            dense
            no-caps
            :icon="mdiChevronLeft"
            :aria-label="zhCN.jobs.prev"
            :disable="state.page <= 1"
            @click="goPage(state.page - 1)"
          />
          <q-btn
            flat
            dense
            no-caps
            :icon="mdiChevronRight"
            :aria-label="zhCN.jobs.next"
            :disable="state.page >= totalPages"
            @click="goPage(state.page + 1)"
          />
        </div>
      </template>
    </q-table>

    <q-drawer v-model="detailOpen" side="right" bordered :width="420" overlay>
      <div v-if="detail" class="q-pa-md">
        <div class="row items-center q-mb-md">
          <div>
            <div class="text-subtitle1 text-weight-medium qb-mono">{{ detail.group }}.{{ detail.name }}</div>
            <div class="text-caption qb-muted qb-mono">{{ detail.jobType }}</div>
          </div>
          <q-space />
          <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="detailOpen = false" />
        </div>

        <q-card v-if="detail.pauseReason" flat bordered class="q-mb-md">
          <q-card-section class="q-py-sm">
            <div class="text-caption qb-muted">{{ zhCN.jobs.pauseReason }}</div>
            <div class="text-body2">{{ detail.pauseReason.reason || '—' }}</div>
            <div class="text-caption qb-muted">
              {{ detail.pauseReason.user }} · {{ formatDateTime(detail.pauseReason.timestampUtc) }}
            </div>
          </q-card-section>
        </q-card>

        <div class="text-caption qb-muted q-mb-xs">{{ zhCN.jobs.dataMap }}</div>
        <q-list v-if="Object.keys(detail.jobDataMap).length > 0" dense bordered class="qb-rounded q-mb-md">
          <q-item v-for="(value, key) in detail.jobDataMap" :key="key">
            <q-item-section>
              <q-item-label class="qb-mono">{{ key }}</q-item-label>
              <q-item-label caption class="qb-mono">{{ value }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>
        <div v-else class="text-caption qb-muted q-mb-md">{{ zhCN.jobs.noDataMap }}</div>

        <!-- 该任务 24 小时的执行统计；存储不支持时整块不显示。 -->
        <template v-if="jobStats">
          <div class="text-caption qb-muted q-mb-xs">{{ zhCN.stats.title }}（{{ zhCN.stats.range24h }}）</div>
          <div class="row q-col-gutter-sm q-mb-md">
            <div v-for="card in statsCards" :key="card.label" class="col-6">
              <q-card flat bordered>
                <q-card-section class="q-py-sm">
                  <div class="text-caption qb-muted">{{ card.label }}</div>
                  <div class="text-subtitle2 qb-mono">{{ card.value }}</div>
                </q-card-section>
              </q-card>
            </div>
          </div>
        </template>

        <div class="text-caption qb-muted q-mb-xs">{{ zhCN.jobs.triggers }}</div>
        <q-list v-if="detail.triggers.length > 0" dense bordered class="qb-rounded">
          <q-item v-for="trigger in detail.triggers" :key="`${trigger.group}.${trigger.name}`">
            <q-item-section avatar>
              <q-icon
                :name="levelIcon(triggerStateMeta(trigger.state).level)"
                :class="levelClass(triggerStateMeta(trigger.state).level)"
                size="18px"
              />
            </q-item-section>
            <q-item-section>
              <q-item-label class="qb-mono">{{ trigger.group }}.{{ trigger.name }}</q-item-label>
              <q-item-label caption class="qb-muted">{{ trigger.schedule }}</q-item-label>
            </q-item-section>
            <q-item-section side>
              <div class="text-caption qb-mono text-right">
                {{ triggerStateMeta(trigger.state).label }}
              </div>
            </q-item-section>
          </q-item>
        </q-list>
        <div v-else class="text-caption qb-muted">{{ zhCN.jobs.noTriggers }}</div>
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
  mdiMagnify,
  mdiPlus,
  mdiRefresh,
} from '@mdi/js'

import { api, query } from '@/api/client'
import { createListState, loadJobs, matchOptions } from '@/api/lists'
import type { ListState } from '@/api/lists'
import type { JobDetail, JobSummary, JobTypeDescriptor, Statistics } from '@/api/types'
import CreateJobDialog from '@/components/CreateJobDialog.vue'
import { formatDateTime, formatMilliseconds } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass, levelIcon, triggerStateMeta } from '@/theme/status'

interface JobRow extends JobSummary {
  key: string
}

const $q = useQuasar()

const state = ref<ListState>(createListState())
const rows = ref<JobRow[]>([])
const total = ref(0)
const totalPages = ref(1)
const groups = ref<string[]>([])
const loading = ref(false)
const error = ref<string | null>(null)
const updatedAt = ref<Date | null>(null)
const stale = ref(false)

const selected = ref<JobRow[]>([])
const acting = ref(false)

const detailOpen = ref(false)
const detail = ref<JobDetail | null>(null)

const jobTypes = ref<JobTypeDescriptor[]>([])
const createOpen = ref(false)
const readOnly = ref(false)

const canCreate = computed(() => jobTypes.value.length > 0)

const jobStats = ref<Statistics | null>(null)

const statsCards = computed(() => {
  const stats = jobStats.value

  if (!stats) {
    return []
  }

  const rate = stats.successRate === null || stats.successRate === undefined
    ? '—'
    : `${(stats.successRate * 100).toFixed(1)}%`

  return [
    { label: zhCN.stats.total, value: String(stats.total) },
    { label: zhCN.stats.successRate, value: rate },
    { label: zhCN.stats.average, value: formatMilliseconds(stats.averageDurationMs) },
    { label: zhCN.stats.consecutive, value: String(stats.consecutiveFailures) },
  ]
})

const groupOptions = computed(() => groups.value)

const columns: QTableColumn<JobRow>[] = [
  { name: 'job', label: '任务', field: 'name', align: 'left', sortable: false },
  { name: 'type', label: '类型与标记', field: 'jobType', align: 'left' },
  { name: 'next', label: '下次触发', field: 'nextFireTimeUtc', align: 'left' },
  { name: 'triggerCount', label: '触发器', field: 'triggerCount', align: 'right' },
  { name: 'actions', label: '', field: 'key', align: 'right' },
]

function shortType(fullName: string): string {
  const index = fullName.lastIndexOf('.')
  return index < 0 ? fullName : fullName.slice(index + 1)
}

function flags(job: JobSummary): string[] {
  const result: string[] = []

  if (job.durable) {
    result.push('durable')
  }

  if (job.concurrentExecutionDisallowed) {
    result.push('禁止并发')
  }

  if (job.persistJobDataAfterExecution) {
    result.push('保留数据')
  }

  if (job.requestsRecovery) {
    result.push('恢复')
  }

  return result
}

async function reload(): Promise<void> {
  loading.value = true

  try {
    const page = await loadJobs(state.value)

    rows.value = page.items.map((item) => ({ ...item, key: `${item.group}.${item.name}` }))
    total.value = page.totalCount
    totalPages.value = Math.max(1, page.totalPages)
    error.value = null
    stale.value = false
    updatedAt.value = new Date()

    // 页码越界时（例如删除后）退回最后一页。
    if (state.value.page > totalPages.value) {
      state.value.page = totalPages.value
      await reload()
    }
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
    stale.value = rows.value.length > 0
  } finally {
    loading.value = false
  }
}

async function loadGroups(): Promise<void> {
  try {
    const page = await api.get<{ items: Array<{ group: string }> }>('jobs?pageSize=200')
    groups.value = [...new Set(page.items.map((item) => item.group))].sort()
  } catch {
    // 组列表拿不到时仍可按名称筛选。
  }
}

function onFilterChange(): void {
  // 筛选变化必须回到第一页。
  state.value.page = 1
  selected.value = []
  void reload()
}

function goPage(page: number): void {
  state.value.page = Math.max(1, Math.min(page, totalPages.value))
  void reload()
}

function onRequest(request: { pagination: { page: number } }): void {
  goPage(request.pagination.page)
}

async function openDetail(row: JobRow): Promise<void> {
  detailOpen.value = true
  detail.value = null
  jobStats.value = null

  try {
    detail.value = await api.get<JobDetail>(
      `jobs/detail?name=${encodeURIComponent(row.name)}&group=${encodeURIComponent(row.group)}`,
    )
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
    detailOpen.value = false
    return
  }

  // 统计是附加信息：拿不到就不显示，不影响详情本身。
  try {
    const stats = await api.get<Statistics>(
      'stats' + query({ range: '24h', name: row.name, group: row.group }),
    )
    jobStats.value = stats.supported ? stats : null
  } catch {
    jobStats.value = null
  }
}

async function bulk(action: 'pause' | 'resume' | 'trigger'): Promise<void> {
  await runBulk(action, async (items) => api.post('jobs/actions/bulk', { action, items }))
}

function confirmBulkDelete(): void {
  $q.dialog({
    title: zhCN.jobs.deleteConfirmTitle,
    message: zhCN.jobs.deleteConfirmBody.replace('{count}', String(selected.value.length)),
    cancel: true,
    persistent: true,
  }).onOk(() => {
    void runBulk('delete', async (items) => api.post('jobs/actions/bulk', { action: 'delete', items }))
  })
}

async function runBulk(
  action: string,
  call: (items: Array<{ name: string; group: string }>) => Promise<unknown>,
): Promise<void> {
  if (selected.value.length === 0) {
    return
  }

  acting.value = true

  try {
    const items = selected.value.map((row) => ({ name: row.name, group: row.group }))
    const result = (await call(items)) as { succeeded?: number; failed?: number }

    $q.notify({
      type: (result.failed ?? 0) === 0 ? 'positive' : 'warning',
      message: `${action}：${zhCN.states.succeeded} ${result.succeeded ?? items.length}，${zhCN.states.failed} ${result.failed ?? 0}`,
    })

    selected.value = []
    await reload()
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
  } finally {
    acting.value = false
  }
}

async function loadJobTypes(): Promise<void> {
  try {
    const result = await api.get<{ items: JobTypeDescriptor[]; enabled: boolean }>('job-types')
    jobTypes.value = result.enabled ? result.items : []
  } catch {
    // 目录拿不到时不显示「新建任务」，不影响列表本身。
    jobTypes.value = []
  }
}

function onCreated(): void {
  void loadGroups()
  void reload()
}

onMounted(async () => {
  const meta = await api.get<{ readOnly: boolean }>('meta').catch(() => null)
  readOnly.value = meta?.readOnly ?? false

  await loadJobTypes()
  await loadGroups()
  await reload()
})
</script>
