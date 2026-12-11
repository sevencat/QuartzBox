<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.running }}</div>
      <q-space />
      <span v-if="updatedAt" class="text-caption qb-muted">
        {{ zhCN.app.lastUpdated }} {{ formatDateTime(updatedAt) }}
      </span>
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loading" @click="reload" />
    </div>

    <q-banner dense class="bg-blue-1 text-blue-10 q-mb-md">
      <template #avatar>
        <q-icon :name="mdiInformationOutline" color="blue-8" />
      </template>
      {{ zhCN.running.scope }}
    </q-banner>

    <q-banner v-if="error" class="bg-red-1 text-red-9 q-mb-md" dense>
      <template #avatar>
        <q-icon :name="mdiAlertCircleOutline" color="red-8" />
      </template>
      {{ error }}
      <template #action>
        <q-btn flat dense no-caps :label="zhCN.app.retry" @click="reload" />
      </template>
    </q-banner>

    <q-card v-if="items.length === 0 && !loading" flat bordered>
      <q-card-section class="text-body2 qb-muted">{{ zhCN.running.empty }}</q-card-section>
    </q-card>

    <q-list v-else bordered separator class="qb-rounded">
      <q-item v-for="item in items" :key="item.fireInstanceId" class="q-py-md">
        <q-item-section avatar top>
          <q-icon :name="mdiProgressClock" :class="levelClass('info')" size="22px" />
        </q-item-section>

        <q-item-section>
          <q-item-label>
            <span class="qb-mono">{{ item.jobGroup }}.{{ item.jobName }}</span>
            <q-badge v-if="item.recovering" color="amber-8" class="q-ml-xs" :label="zhCN.running.refire" />
          </q-item-label>
          <q-item-label caption class="qb-muted">
            <span class="qb-mono">{{ item.triggerGroup }}.{{ item.triggerName }}</span>
            · {{ shortType(item.jobType) }}
          </q-item-label>
          <q-item-label caption class="qb-muted">
            {{ zhCN.running.fireTime }} {{ formatDateTime(item.fireTimeUtc) }}
            · {{ zhCN.running.elapsed }} {{ formatDuration(item.elapsedSeconds) }}
          </q-item-label>

          <!-- 进度：任务用 IJobProgress 上报后才有；没上报过就不占位置。 -->
          <div v-if="item.progress" class="q-mt-xs">
            <div class="row items-center no-wrap q-gutter-xs">
              <q-linear-progress
                :value="item.progress.percent / 100"
                size="6px"
                rounded
                class="col"
                :color="item.progress.percent >= 100 ? 'positive' : 'primary'"
                :aria-label="zhCN.running.progress"
              />
              <span class="text-caption qb-mono">{{ formatPercent(item.progress.percent) }}</span>
            </div>
            <div v-if="item.progress.message" class="text-caption qb-muted q-mt-xs">
              {{ item.progress.message }}
            </div>
          </div>
        </q-item-section>

        <q-item-section side top>
          <q-btn
            flat
            dense
            no-caps
            color="negative"
            :label="zhCN.running.interrupt"
            :loading="interrupting === item.fireInstanceId"
            :disable="readOnly"
            @click="confirmInterrupt(item)"
          />
        </q-item-section>
      </q-item>
    </q-list>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useQuasar } from 'quasar'
import { mdiAlertCircleOutline, mdiInformationOutline, mdiProgressClock, mdiRefresh } from '@mdi/js'

import { api } from '@/api/client'
import type { Meta } from '@/api/types'
import { formatDateTime, formatDuration, formatPercent } from '@/composables/useFormat'
import { useResource } from '@/composables/useResource'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass } from '@/theme/status'

interface RunningFiring {
  fireInstanceId: string
  jobName: string
  jobGroup: string
  jobType: string
  triggerName: string
  triggerGroup: string
  fireTimeUtc: string
  scheduledFireTimeUtc?: string | null
  elapsedSeconds: number
  refireCount: number
  recovering: boolean
  progress?: ProgressInfo | null
}

/** 任务上报的进度快照；只有运行中、且任务调过 IJobProgress 才有。 */
interface ProgressInfo {
  percent: number
  message?: string | null
  updatedAtUtc: string
}

interface RunningPayload {
  items: RunningFiring[]
  count: number
  scope: string
}

const $q = useQuasar()

const meta = ref<Meta | null>(null)
const readOnly = ref(false)
const interrupting = ref<string | null>(null)

/**
 * 运行中的任务变化很快，用 1 秒轮询；
 * useResource 会在标签页隐藏时停表，避免后台空转。
 */
const { data, error, loading, updatedAt, reload } = useResource<RunningPayload>(() => 'running', {
  intervalMs: 1000,
})

const items = computed(() => data.value?.items ?? [])

function shortType(fullName: string): string {
  const index = fullName.lastIndexOf('.')
  return index < 0 ? fullName : fullName.slice(index + 1)
}

function confirmInterrupt(item: RunningFiring): void {
  $q.dialog({
    title: zhCN.running.interrupt,
    message: `${item.jobGroup}.${item.jobName}\n${zhCN.running.interruptConfirm}`,
    cancel: true,
    persistent: true,
  }).onOk(() => {
    void interrupt(item)
  })
}

async function interrupt(item: RunningFiring): Promise<void> {
  interrupting.value = item.fireInstanceId

  try {
    // 中断按 job key 定位：Quartz 3 的 Interrupt(JobKey) 会拒绝该任务当前所有 firing。
    await api.post('jobs/actions/interrupt', { name: item.jobName, group: item.jobGroup })
    $q.notify({ type: 'positive', message: zhCN.running.interrupt })

    await reload()
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
  } finally {
    interrupting.value = null
  }
}

onMounted(async () => {
  meta.value = await api.get<Meta>('meta').catch(() => null)
  readOnly.value = meta.value?.readOnly ?? false
})
</script>
