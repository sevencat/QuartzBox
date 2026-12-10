<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.agenda }}</div>
      <q-space />
      <span v-if="stale" class="text-caption text-orange-8">{{ zhCN.app.stale }}</span>
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

    <q-card flat bordered class="q-mb-md">
      <q-card-section>
        <div class="row q-col-gutter-sm items-center">
          <div class="col-12 col-sm-4 col-md-3">
            <q-select
              v-model="windowKey"
              :options="windowOptions"
              dense
              outlined
              emit-value
              map-options
              :label="zhCN.agenda.window"
              @update:model-value="reload"
            />
          </div>
          <div class="col-12 col-sm-4 col-md-3">
            <q-select
              v-model="group"
              :options="groupOptions"
              dense
              outlined
              emit-value
              map-options
              clearable
              :label="zhCN.agenda.group"
              @update:model-value="reload"
            />
          </div>
          <div class="col-12 col-sm-4 col-md-6">
            <div class="text-caption qb-muted">
              <template v-if="data">
                {{ formatDateTime(data.fromUtc) }} → {{ formatDateTime(data.toUtc) }}
                · {{ data.occurrenceCount }} {{ zhCN.agenda.occurrenceCount }}
                · {{ data.hours.length }} {{ zhCN.agenda.hourCount }}
                · {{ zhCN.agenda.scanned }} {{ data.scannedTriggers }}/{{ data.totalTriggers }}
              </template>
            </div>
          </div>
        </div>

        <div v-if="data?.truncated" class="text-caption text-orange-8 q-mt-sm">
          {{ zhCN.agenda.truncated }}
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

    <q-skeleton v-if="loading && !data" type="rect" height="240px" />

    <template v-else-if="data">
      <q-card v-if="data.overdueCount > 0" flat bordered class="q-mb-md qb-danger-card">
        <q-card-section class="q-pb-none">
          <div class="row items-center q-gutter-sm">
            <q-icon :name="mdiAlertOutline" :class="levelClass('block')" size="20px" />
            <div class="text-subtitle2">{{ zhCN.agenda.overdueTitle }}（{{ data.overdueCount }}）</div>
          </div>
          <div class="text-caption qb-muted q-mt-xs">
            {{ zhCN.agenda.overdueHint }}
          </div>
        </q-card-section>

        <q-list dense separator>
          <q-item
            v-for="item in data.overdue.slice(0, selected.size > 0 ? 200 : 20)"
            :key="`overdue:${item.triggerGroup}.${item.triggerName}`"
            class="qb-row"
            :class="{ 'qb-row-selected': isSelected(item) }"
            clickable
            @click="toggle(item)"
          >
            <q-item-section avatar>
              <q-checkbox :model-value="isSelected(item)" dense @update:model-value="toggle(item)" @click.stop />
            </q-item-section>
            <q-item-section>
              <q-item-label>
                <span class="qb-mono">{{ item.jobGroup }}.{{ item.jobName }}</span>
              </q-item-label>
              <q-item-label caption class="qb-muted">
                <span class="qb-mono">{{ item.triggerGroup }}.{{ item.triggerName }}</span>
                · {{ item.schedule }}
              </q-item-label>
            </q-item-section>
            <q-item-section side>
              <div class="text-caption text-negative">{{ formatDateTime(item.fireTimeUtc) }}</div>
            </q-item-section>
          </q-item>
        </q-list>

        <q-card-actions v-if="data.overdueCount > 20 && selected.size === 0">
          <q-btn
            flat
            dense
            no-caps
            :label="`${zhCN.agenda.overdueMore}（${data.overdueCount}）`"
            disable
          />
        </q-card-actions>
      </q-card>

      <div v-if="data.hours.length === 0 && data.overdueCount === 0" class="text-body2 qb-muted">
        {{ zhCN.agenda.empty }}
      </div>

      <q-card v-for="hour in data.hours" :key="hour.hourUtc" flat bordered class="q-mb-sm">
        <q-card-section class="q-py-sm qb-group-header">
          <div class="row items-center">
            <div class="text-subtitle2">{{ formatHour(hour.hourUtc) }}</div>
            <q-space />
            <div class="text-caption qb-muted">
              {{ hour.items.length }} {{ zhCN.agenda.perHour }} / {{ collapse(hour.items).length }} {{ zhCN.agenda.triggerCount }}
            </div>
          </div>
        </q-card-section>

        <q-separator />

        <q-list dense>
          <q-item
            v-for="row in collapse(hour.items)"
            :key="row.id"
            class="qb-row"
            :class="{ 'qb-row-selected': isSelected(row.first) }"
            clickable
            @click="toggle(row.first)"
          >
            <q-item-section avatar>
              <q-checkbox :model-value="isSelected(row.first)" dense @update:model-value="toggle(row.first)" @click.stop />
            </q-item-section>

            <q-item-section>
              <q-item-label>
                <span class="qb-mono">{{ row.first.jobGroup }}.{{ row.first.jobName }}</span>
                <q-badge
                  v-if="row.first.state !== 'Normal'"
                  color="amber-8"
                  class="q-ml-xs"
                  :label="triggerStateMeta(row.first.state).label"
                />
              </q-item-label>
              <q-item-label caption class="qb-muted">
                <span class="qb-mono">{{ row.first.triggerGroup }}.{{ row.first.triggerName }}</span>
                · {{ row.first.schedule }}
              </q-item-label>
            </q-item-section>

            <q-item-section side>
              <div class="text-caption qb-mono text-right">
                <template v-if="row.count === 1">{{ formatClock(row.first.fireTimeUtc) }}</template>
                <template v-else>
                  {{ row.count }} {{ zhCN.agenda.perHour }}
                  <div class="qb-muted">
                    {{ formatClock(row.first.fireTimeUtc) }}–{{ formatClock(row.last.fireTimeUtc) }}
                  </div>
                </template>
              </div>
            </q-item-section>
          </q-item>
        </q-list>
      </q-card>

      <q-footer v-if="selected.size > 0" class="qb-selection bg-primary text-white">
        <div class="row items-center q-px-md q-py-sm">
          <div class="text-body2">{{ zhCN.agenda.selected }} {{ selected.size }} {{ zhCN.agenda.triggerCount }}</div>
          <q-space />
          <q-btn flat dense no-caps color="white" :label="zhCN.app.clear" @click="clearSelection" />
          <q-btn
            flat
            dense
            no-caps
            color="white"
            :label="zhCN.agenda.resume"
            :loading="applying"
            @click="apply('resume')"
          />
          <q-btn
            flat
            dense
            no-caps
            color="white"
            :label="zhCN.agenda.pause"
            :loading="applying"
            @click="apply('pause')"
          />
        </div>
      </q-footer>
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useQuasar } from 'quasar'
import { mdiAlertCircleOutline, mdiAlertOutline, mdiRefresh } from '@mdi/js'

import { api } from '@/api/client'
import type { Meta, Paged, TriggerSummary } from '@/api/types'
import { formatClock, formatDateTime, formatHour } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass, triggerStateMeta } from '@/theme/status'

interface AgendaOccurrence {
  triggerName: string
  triggerGroup: string
  jobName: string
  jobGroup: string
  fireTimeUtc: string
  nextFireTimeUtc?: string | null
  state: string
  schedule: string
  isOverdue: boolean
}

interface AgendaHourGroup {
  hourUtc: string
  items: AgendaOccurrence[]
}

interface Agenda {
  fromUtc: string
  toUtc: string
  nowUtc: string
  scannedTriggers: number
  totalTriggers: number
  occurrenceCount: number
  truncated: boolean
  overdueCount: number
  overdue: AgendaOccurrence[]
  hours: AgendaHourGroup[]
}

const $q = useQuasar()

const windowKey = ref('24h')
const group = ref<string | null>(null)
const groups = ref<string[]>([])
const meta = ref<Meta | null>(null)

const data = ref<Agenda | null>(null)
const error = ref<string | null>(null)
const loading = ref(false)
const updatedAt = ref<Date | null>(null)
const stale = ref(false)

const selected = ref(new Map<string, AgendaOccurrence>())
const applying = ref(false)

const windowOptions = [
  { value: '1h', label: zhCN.agenda.window1h },
  { value: 'today', label: zhCN.agenda.windowToday },
  { value: '24h', label: zhCN.agenda.window24h },
  { value: '7d', label: zhCN.agenda.window7d },
]

const groupOptions = computed(() =>
  groups.value.map((item) => ({ label: item, value: item })),
)

function key(item: AgendaOccurrence): string {
  return `${item.triggerGroup}.${item.triggerName}`
}

function isSelected(item: AgendaOccurrence): boolean {
  return selected.value.has(key(item))
}

/**
 * 同一小时里同一触发器可能触发很多次（例如每 10 秒一次）。
 * 把它们折叠成一行，否则一个高频任务会把整页占满。
 */
interface CollapsedRow {
  id: string
  first: AgendaOccurrence
  last: AgendaOccurrence
  count: number
}

function collapse(items: AgendaOccurrence[]): CollapsedRow[] {
  const rows = new Map<string, CollapsedRow>()

  for (const item of items) {
    const id = key(item)
    const existing = rows.get(id)

    if (existing) {
      existing.last = item
      existing.count++
    } else {
      rows.set(id, { id, first: item, last: item, count: 1 })
    }
  }

  return [...rows.values()]
}

function toggle(item: AgendaOccurrence): void {
  const next = new Map(selected.value)
  const id = key(item)

  if (next.has(id)) {
    next.delete(id)
  } else {
    next.set(id, item)
  }

  selected.value = next
}

function clearSelection(): void {
  selected.value = new Map()
}

async function reload(): Promise<void> {
  loading.value = true

  try {
    const params = new URLSearchParams({ window: windowKey.value })

    if (group.value) {
      params.set('group', group.value)
    }

    data.value = await api.get<Agenda>(`agenda?${params.toString()}`)
    error.value = null
    stale.value = false
    updatedAt.value = new Date()

    // 保留仍然存在的选中项，避免刷新后整批丢失。
    const alive = new Set<string>()

    for (const hour of data.value.hours) {
      for (const item of hour.items) {
        alive.add(key(item))
      }
    }

    for (const item of data.value.overdue) {
      alive.add(key(item))
    }

    const next = new Map<string, AgendaOccurrence>()

    for (const [id, item] of selected.value) {
      if (alive.has(id)) {
        next.set(id, item)
      }
    }

    selected.value = next
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
    stale.value = data.value !== null
  } finally {
    loading.value = false
  }
}

async function loadGroups(): Promise<void> {
  try {
    const page = await api.get<Paged<TriggerSummary>>('triggers?pageSize=200')
    groups.value = [...new Set(page.items.map((item) => item.group))].sort()
  } catch {
    // 拿不到组列表时仍可用「全部」，不影响主流程。
  }
}

async function apply(action: 'pause' | 'resume'): Promise<void> {
  if (selected.value.size === 0) {
    return
  }

  applying.value = true

  try {
    const items = [...selected.value.values()].map((item) => ({
      name: item.triggerName,
      group: item.triggerGroup,
      reason: action === 'pause' ? zhCN.agenda.pauseReason : undefined,
    }))

    const result = await api.post<{ succeeded: number; failed: number }>('triggers/actions/bulk', {
      action,
      items,
    })

    const verb = action === 'pause' ? zhCN.agenda.pause : zhCN.agenda.resume
    $q.notify({
      type: result.failed === 0 ? 'positive' : 'warning',
      message: `${verb}：${zhCN.states.succeeded} ${result.succeeded}，${zhCN.states.failed} ${result.failed}`,
    })

    clearSelection()
    await reload()
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
  } finally {
    applying.value = false
  }
}

onMounted(async () => {
  meta.value = await api.get<Meta>('meta').catch(() => null)
  await loadGroups()
  await reload()
})

defineExpose({ reload })
</script>

<style lang="scss" scoped>
/* 分组标题底色、选中行、危险卡片、状态语义都在 src/styles/quartzbox.scss。
   这里只保留本页独有的粘性操作栏。 */
.qb-selection {
  position: sticky;
  bottom: 0;
  z-index: 10;
}
</style>
