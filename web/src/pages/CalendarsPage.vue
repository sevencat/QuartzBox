<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.calendars }}</div>
      <q-space />
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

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
      row-key="name"
      :loading="loading"
      :rows-per-page-options="[0]"
      :pagination="{ rowsPerPage: 0 }"
      :no-data-label="zhCN.calendars.empty"
      dense
      flat
      bordered
    >
      <template #body-cell-name="props">
        <q-td :props="props">
          <div class="qb-mono">{{ props.row.name }}</div>
        </q-td>
      </template>

      <template #body-cell-type="props">
        <q-td :props="props">
          <q-chip dense size="sm">{{ props.row.calendarType }}</q-chip>
        </q-td>
      </template>

      <template #body-cell-usedBy="props">
        <q-td :props="props">
          <div class="text-caption">
            {{ props.row.usedByTriggerCount }}
          </div>
        </q-td>
      </template>

      <template #body-cell-actions="props">
        <q-td :props="props">
          <q-btn flat dense round :icon="mdiChevronRight" :aria-label="zhCN.calendars.type" @click.stop="openDetail(props.row)" />
        </q-td>
      </template>
    </q-table>

    <q-drawer v-model="detailOpen" side="right" bordered :width="420" overlay>
      <div v-if="detail" class="q-pa-md">
        <div class="row items-center q-mb-md">
          <div>
            <div class="text-subtitle1 text-weight-medium qb-mono">{{ detail.name }}</div>
            <div class="text-caption qb-muted">{{ detail.calendarType }}</div>
          </div>
          <q-space />
          <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="detailOpen = false" />
        </div>

        <div v-if="detail.description" class="text-body2 q-mb-md">{{ detail.description }}</div>

        <div class="text-caption qb-muted q-mb-xs">{{ zhCN.calendars.usedByTriggers }}</div>
        <q-list v-if="detail.usedByTriggers.length > 0" dense bordered class="qb-rounded">
          <q-item v-for="trigger in detail.usedByTriggers" :key="trigger">
            <q-item-section>
              <q-item-label class="qb-mono">{{ trigger }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>
        <div v-else class="text-caption qb-muted">{{ zhCN.calendars.notUsed }}</div>
      </div>
    </q-drawer>
  </q-page>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { useQuasar } from 'quasar'
import type { QTableColumn } from 'quasar'
import { mdiAlertCircleOutline, mdiChevronRight, mdiClose, mdiRefresh } from '@mdi/js'

import { api } from '@/api/client'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'

interface CalendarSummary {
  name: string
  calendarType: string
  description?: string | null
  usedByTriggerCount: number
}

interface CalendarDetail {
  name: string
  calendarType: string
  description?: string | null
  usedByTriggers: string[]
}

const $q = useQuasar()

const rows = ref<CalendarSummary[]>([])
const loading = ref(false)
const error = ref<string | null>(null)
const updatedAt = ref<Date | null>(null)

const detailOpen = ref(false)
const detail = ref<CalendarDetail | null>(null)

const columns: QTableColumn<CalendarSummary>[] = [
  { name: 'name', label: zhCN.calendars.name, field: 'name', align: 'left' },
  { name: 'type', label: zhCN.calendars.type, field: 'calendarType', align: 'left' },
  { name: 'description', label: zhCN.calendars.description, field: 'description', align: 'left' },
  { name: 'usedBy', label: zhCN.calendars.usedBy, field: 'usedByTriggerCount', align: 'right' },
  { name: 'actions', label: '', field: 'name', align: 'right' },
]

async function reload(): Promise<void> {
  loading.value = true

  try {
    rows.value = await api.get<CalendarSummary[]>('calendars')
    error.value = null
    updatedAt.value = new Date()
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
  } finally {
    loading.value = false
  }
}

async function openDetail(row: CalendarSummary): Promise<void> {
  detailOpen.value = true
  detail.value = null

  try {
    detail.value = await api.get<CalendarDetail>(`calendars/detail?name=${encodeURIComponent(row.name)}`)
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
    detailOpen.value = false
  }
}

onMounted(reload)
</script>
