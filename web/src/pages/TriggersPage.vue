<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.triggers }}</div>
      <q-space />
      <span v-if="stale" class="text-caption text-orange-8">{{ zhCN.app.stale }}</span>
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

    <q-card flat bordered class="q-mb-md">
      <q-card-section class="q-py-sm">
        <div class="row q-col-gutter-sm items-center">
          <div class="col-12 col-sm-4 col-md-3">
            <q-input
              v-model="state.name"
              dense
              outlined
              clearable
              :label="zhCN.triggers.nameFilter"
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
              :label="zhCN.triggers.match"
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
              :label="zhCN.triggers.group"
              @update:model-value="onFilterChange"
            />
          </div>

          <div class="col-12 col-md-3">
            <q-select
              v-model="stateFilter"
              :options="stateOptions"
              dense
              outlined
              emit-value
              map-options
              clearable
              :label="zhCN.triggers.state"
              @update:model-value="onFilterChange"
            />
          </div>

          <q-space />

          <div v-if="selected.length > 0" class="col-auto row q-gutter-xs items-center">
            <span class="text-caption">{{ zhCN.triggers.selected }} {{ selected.length }}</span>
            <q-btn flat dense no-caps :label="zhCN.triggers.pause" :loading="acting" @click="bulk('pause')" />
            <q-btn flat dense no-caps :label="zhCN.triggers.resume" :loading="acting" @click="bulk('resume')" />
            <q-btn flat dense no-caps :label="zhCN.triggers.resetError" :loading="acting" @click="bulk('resetError')" />
            <q-btn flat dense no-caps color="negative" :label="zhCN.triggers.delete" :loading="acting" @click="confirmBulkDelete" />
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
      @request="onRequest"
    >
      <template #body-cell-state="props">
        <q-td :props="props">
          <div class="row items-center no-wrap q-gutter-xs">
            <q-icon
              :name="levelIcon(triggerStateMeta(props.row.state).level)"
              :class="levelClass(triggerStateMeta(props.row.state).level)"
              size="16px"
            />
            <span class="text-caption">{{ triggerStateMeta(props.row.state).label }}</span>
          </div>
          <q-chip
            v-if="props.row.pauseReason"
            dense
            size="sm"
            color="amber-2"
            text-color="amber-10"
            class="q-mt-xs"
            :label="props.row.pauseReason.reason || zhCN.states.paused"
          />
        </q-td>
      </template>

      <template #body-cell-trigger="props">
        <q-td :props="props">
          <div class="qb-mono">{{ props.row.name }}</div>
          <div class="text-caption qb-muted">{{ props.row.group }} · {{ props.row.triggerType }}</div>
        </q-td>
      </template>

      <template #body-cell-schedule="props">
        <q-td :props="props">
          <div class="text-caption">{{ props.row.schedule }}</div>
        </q-td>
      </template>

      <template #body-cell-next="props">
        <q-td :props="props">
          <span v-if="props.row.nextFireTimeUtc" class="qb-mono text-caption">
            {{ formatDateTime(props.row.nextFireTimeUtc) }}
          </span>
          <span v-else class="qb-muted text-caption">{{ zhCN.triggers.never }}</span>
        </q-td>
      </template>

      <template #body-cell-actions="props">
        <q-td :props="props">
          <q-btn flat dense round :icon="mdiChevronRight" :aria-label="zhCN.triggers.detail" @click.stop="openDetail(props.row)" />
        </q-td>
      </template>

      <template #bottom>
        <div class="row full-width items-center q-py-sm">
          <div class="text-caption qb-muted">
            {{ zhCN.triggers.total }} {{ total }} · {{ zhCN.triggers.page }} {{ state.page }}/{{ totalPages }}
          </div>
          <q-space />
          <q-btn
            flat
            dense
            no-caps
            :icon="mdiChevronLeft"
            :aria-label="zhCN.triggers.prev"
            :disable="state.page <= 1"
            @click="goPage(state.page - 1)"
          />
          <q-btn
            flat
            dense
            no-caps
            :icon="mdiChevronRight"
            :aria-label="zhCN.triggers.next"
            :disable="state.page >= totalPages"
            @click="goPage(state.page + 1)"
          />
        </div>
      </template>
    </q-table>

    <q-drawer v-model="detailOpen" side="right" bordered :width="440" overlay>
      <div v-if="detail" class="q-pa-md">
        <div class="row items-center q-mb-md">
          <div>
            <div class="text-subtitle1 text-weight-medium qb-mono">
              {{ detail.trigger.group }}.{{ detail.trigger.name }}
            </div>
            <div class="text-caption qb-muted">
              任务 <span class="qb-mono">{{ detail.trigger.jobGroup }}.{{ detail.trigger.jobName }}</span>
            </div>
          </div>
          <q-space />
          <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="detailOpen = false" />
        </div>

        <q-banner v-if="detail.isTriggerGroupPaused" dense class="bg-amber-1 text-amber-10 q-mb-sm">
          {{ zhCN.triggers.triggerGroupPaused }}
        </q-banner>
        <q-banner v-if="detail.isJobGroupPaused" dense class="bg-amber-1 text-amber-10 q-mb-sm">
          {{ zhCN.triggers.jobGroupPaused }}
        </q-banner>

        <q-list dense bordered class="qb-rounded q-mb-md">
          <q-item>
            <q-item-section>
              <q-item-label caption>{{ zhCN.triggers.schedule }}</q-item-label>
              <q-item-label>{{ detail.trigger.schedule }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="detail.trigger.cronExpression">
            <q-item-section>
              <q-item-label caption>cron</q-item-label>
              <q-item-label class="qb-mono">{{ detail.trigger.cronExpression }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item>
            <q-item-section>
              <q-item-label caption>{{ zhCN.triggers.nextFire }}</q-item-label>
              <q-item-label>
                {{ detail.trigger.nextFireTimeUtc ? formatDateTime(detail.trigger.nextFireTimeUtc) : zhCN.triggers.never }}
              </q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="detail.trigger.previousFireTimeUtc">
            <q-item-section>
              <q-item-label caption>{{ zhCN.triggers.lastFire }}</q-item-label>
              <q-item-label>{{ formatDateTime(detail.trigger.previousFireTimeUtc) }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="detail.trigger.calendarName">
            <q-item-section>
              <q-item-label caption>日历</q-item-label>
              <q-item-label class="qb-mono">{{ detail.trigger.calendarName }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>

        <div class="text-caption qb-muted q-mb-xs">{{ zhCN.triggers.upcoming }}</div>
        <q-list v-if="detail.upcomingFireTimes.length > 0" dense bordered class="qb-rounded q-mb-md">
          <q-item v-for="time in detail.upcomingFireTimes" :key="time">
            <q-item-section>
              <q-item-label class="qb-mono">{{ formatDateTime(time) }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>
        <div v-else class="text-caption qb-muted q-mb-md">{{ zhCN.triggers.never }}</div>

        <div v-if="Object.keys(detail.jobDataMap).length > 0">
          <div class="text-caption qb-muted q-mb-xs">JobDataMap</div>
          <q-list dense bordered class="qb-rounded">
            <q-item v-for="(value, key) in detail.jobDataMap" :key="key">
              <q-item-section>
                <q-item-label class="qb-mono">{{ key }}</q-item-label>
                <q-item-label caption class="qb-mono">{{ value }}</q-item-label>
              </q-item-section>
            </q-item>
          </q-list>
        </div>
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
  mdiRefresh,
} from '@mdi/js'

import { api } from '@/api/client'
import { createListState, loadTriggers, matchOptions } from '@/api/lists'
import type { ListState } from '@/api/lists'
import type { TriggerSummary } from '@/api/types'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass, levelIcon, triggerStateMeta } from '@/theme/status'

interface TriggerDetailPayload {
  trigger: TriggerSummary
  jobDataMap: Record<string, string>
  isJobGroupPaused: boolean
  isTriggerGroupPaused: boolean
  upcomingFireTimes: string[]
}

interface TriggerRow extends TriggerSummary {
  key: string
}

const $q = useQuasar()

const state = ref<ListState>(createListState())
const stateFilter = ref<string | null>(null)
const rows = ref<TriggerRow[]>([])
const total = ref(0)
const totalPages = ref(1)
const groups = ref<string[]>([])
const stateCounts = ref<Record<string, number>>({})
const loading = ref(false)
const error = ref<string | null>(null)
const updatedAt = ref<Date | null>(null)
const stale = ref(false)

const selected = ref<TriggerRow[]>([])
const acting = ref(false)

const detailOpen = ref(false)
const detail = ref<TriggerDetailPayload | null>(null)

const groupOptions = computed(() => groups.value)

const stateOptions = computed(() => {
  const base = [
    { label: zhCN.states.normal, value: 'Normal' },
    { label: zhCN.states.paused, value: 'Paused' },
    { label: zhCN.states.blocked, value: 'Blocked' },
    { label: zhCN.states.error, value: 'Error' },
    { label: zhCN.states.complete, value: 'Complete' },
  ]

  return base.map((option) => {
    const count = stateCounts.value[option.value] ?? 0
    return { label: `${option.label} (${count})`, value: option.value }
  })
})

const columns: QTableColumn<TriggerRow>[] = [
  { name: 'state', label: '状态', field: 'state', align: 'left' },
  { name: 'trigger', label: '触发器', field: 'name', align: 'left' },
  { name: 'schedule', label: '调度', field: 'schedule', align: 'left' },
  { name: 'next', label: '下次触发', field: 'nextFireTimeUtc', align: 'left' },
  { name: 'actions', label: '', field: 'key', align: 'right' },
]

async function reload(): Promise<void> {
  loading.value = true

  try {
    const page = await loadTriggers(state.value, stateFilter.value)

    rows.value = page.items.map((item) => ({ ...item, key: `${item.group}.${item.name}` }))
    total.value = page.totalCount
    totalPages.value = Math.max(1, page.totalPages)
    stateCounts.value = page.stateCounts ?? {}
    error.value = null
    stale.value = false
    updatedAt.value = new Date()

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
    const page = await api.get<{ items: Array<{ group: string }> }>('triggers?pageSize=200')
    groups.value = [...new Set(page.items.map((item) => item.group))].sort()
  } catch {
    // 组列表拿不到时仍可按名称筛选。
  }
}

function onFilterChange(): void {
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

async function openDetail(row: TriggerRow): Promise<void> {
  detailOpen.value = true
  detail.value = null

  try {
    detail.value = await api.get<TriggerDetailPayload>(
      `triggers/detail?name=${encodeURIComponent(row.name)}&group=${encodeURIComponent(row.group)}`,
    )
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
    detailOpen.value = false
  }
}

async function bulk(action: 'pause' | 'resume' | 'resetError'): Promise<void> {
  await runBulk(action)
}

function confirmBulkDelete(): void {
  $q.dialog({
    title: zhCN.triggers.deleteConfirmTitle,
    message: zhCN.triggers.deleteConfirmBody.replace('{count}', String(selected.value.length)),
    cancel: true,
    persistent: true,
  }).onOk(() => {
    void runBulk('delete')
  })
}

async function runBulk(action: string): Promise<void> {
  if (selected.value.length === 0) {
    return
  }

  acting.value = true

  try {
    const items = selected.value.map((row) => ({ name: row.name, group: row.group }))
    const result = await api.post<{ succeeded: number; failed: number }>('triggers/actions/bulk', {
      action,
      items,
    })

    $q.notify({
      type: result.failed === 0 ? 'positive' : 'warning',
      message: `${action}：${zhCN.states.succeeded} ${result.succeeded}，${zhCN.states.failed} ${result.failed}`,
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

onMounted(async () => {
  await loadGroups()
  await reload()
})
</script>
