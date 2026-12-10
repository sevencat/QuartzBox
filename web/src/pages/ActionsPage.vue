<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.actions }}</div>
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
      row-key="rowKey"
      :loading="loading"
      :rows-per-page-options="[0]"
      :pagination="{ rowsPerPage: 0 }"
      :no-data-label="zhCN.actions.empty"
      hide-pagination
      wrap-cells
      dense
      flat
      bordered
    >
      <template #body-cell-succeeded="props">
        <q-td :props="props">
          <q-icon
            :name="props.row.succeeded ? mdiCheckCircleOutline : mdiCloseCircleOutline"
            :class="levelClass(props.row.succeeded ? 'ok' : 'block')"
            size="18px"
          />
        </q-td>
      </template>

      <template #body-cell-timestamp="props">
        <q-td :props="props">
          <span class="qb-mono text-caption">{{ formatDateTime(props.row.timestampUtc) }}</span>
        </q-td>
      </template>

      <template #body-cell-action="props">
        <q-td :props="props">
          <div class="qb-mono text-caption">{{ props.row.action }}</div>
        </q-td>
      </template>

      <template #body-cell-target="props">
        <q-td :props="props">
          <div class="qb-mono text-caption qb-break">{{ props.row.target }}</div>
        </q-td>
      </template>

      <template #body-cell-user="props">
        <q-td :props="props">
          <span class="text-caption qb-break">{{ props.row.user }}</span>
        </q-td>
      </template>

      <template #body-cell-message="props">
        <q-td :props="props">
          <span class="text-caption qb-muted">{{ props.row.message || '—' }}</span>
        </q-td>
      </template>
    </q-table>

    <div class="text-caption qb-muted q-mt-sm">{{ zhCN.actions.hint }}</div>
  </q-page>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import type { QTableColumn } from 'quasar'
import { mdiAlertCircleOutline, mdiCheckCircleOutline, mdiCloseCircleOutline, mdiRefresh } from '@mdi/js'

import { api } from '@/api/client'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass } from '@/theme/status'

interface AuditEntry {
  timestampUtc: string
  user: string
  action: string
  target: string
  succeeded: boolean
  message?: string | null
  rowKey?: string
}

const rows = ref<AuditEntry[]>([])
const loading = ref(false)
const error = ref<string | null>(null)
const updatedAt = ref<Date | null>(null)

const columns: QTableColumn<AuditEntry>[] = [
  { name: 'succeeded', label: '', field: 'succeeded', align: 'left' },
  { name: 'timestamp', label: zhCN.actions.timestamp, field: 'timestampUtc', align: 'left' },
  { name: 'action', label: zhCN.actions.action, field: 'action', align: 'left' },
  { name: 'target', label: zhCN.actions.target, field: 'target', align: 'left' },
  { name: 'user', label: zhCN.actions.user, field: 'user', align: 'left' },
  { name: 'message', label: zhCN.actions.message, field: 'message', align: 'left' },
]

async function reload(): Promise<void> {
  loading.value = true

  try {
    const payload = await api.get<{ enabled: boolean; items: AuditEntry[] }>('actions?count=250')

    // row-key 需要唯一：同一动作可能在同一毫秒内发生两次，用下标兜底。
    rows.value = payload.items.map((item, index) => ({ ...item, rowKey: `${item.timestampUtc}-${index}` }))
    error.value = null
    updatedAt.value = new Date()
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
  } finally {
    loading.value = false
  }
}

onMounted(reload)
</script>
