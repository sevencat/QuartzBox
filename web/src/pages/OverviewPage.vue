<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.overview }}</div>
      <q-space />
      <span v-if="stale" class="text-caption text-orange-8">{{ zhCN.app.stale }}</span>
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

    <q-skeleton v-if="loading && !data" type="rect" height="200px" />

    <template v-else-if="data">
      <div class="row q-col-gutter-md q-mb-md">
        <q-card flat bordered class="col-12 col-md-6">
          <q-card-section>
            <div class="text-caption qb-muted">{{ zhCN.overview.scheduler }}</div>
            <div class="text-h6 q-mt-xs">{{ data.schedulerName }}</div>
            <div class="text-caption qb-muted q-mt-xs">
              {{ zhCN.overview.instance }}: <span class="qb-mono">{{ data.instanceId }}</span>
            </div>
          </q-card-section>

          <q-separator />

          <q-card-section class="q-gutter-y-xs text-body2">
            <div class="row">
              <div class="col qb-muted">{{ zhCN.overview.version }}</div>
              <div class="col text-right qb-mono">{{ data.version }}</div>
            </div>
            <div class="row">
              <div class="col qb-muted">{{ zhCN.overview.uptime }}</div>
              <div class="col text-right">{{ data.runningSinceUtc ? formatDateTime(data.runningSinceUtc) : '—' }}</div>
            </div>
            <div class="row">
              <div class="col qb-muted">{{ zhCN.overview.persistentStore }}</div>
              <div class="col text-right">{{ data.persistentStore ? zhCN.overview.yes : zhCN.overview.no }}</div>
            </div>
            <div class="row">
              <div class="col qb-muted">{{ zhCN.overview.clustered }}</div>
              <div class="col text-right">{{ data.clustered ? zhCN.overview.yes : zhCN.overview.no }}</div>
            </div>
          </q-card-section>

          <q-card-actions>
            <q-badge
              :color="data.started ? 'green-7' : 'grey-6'"
              :label="data.started ? zhCN.overview.started : zhCN.overview.standby"
            />
            <q-badge v-if="data.standby" color="amber-8" :label="zhCN.overview.standby" />
            <q-badge v-if="data.shutdown" color="red-8" :label="zhCN.overview.shutdown" />
          </q-card-actions>
        </q-card>

        <q-card flat bordered class="col-12 col-md-6">
          <q-card-section class="q-pb-none">
            <div class="text-caption qb-muted">{{ zhCN.overview.triggerStates }}</div>
          </q-card-section>

          <q-card-section class="q-gutter-y-sm">
            <div v-for="state in stateRows" :key="state.key" class="row items-center">
              <div class="col-4 text-body2">{{ state.label }}</div>
              <div class="col">
                <q-linear-progress :value="state.ratio" :color="state.color" size="8px" rounded track-color="grey-3" />
              </div>
              <div class="col-2 text-right text-body2 qb-mono">{{ state.count }}</div>
            </div>

            <div v-if="data.triggerStates.truncated" class="text-caption text-orange-8">
              {{ zhCN.overview.histogramTruncated }}
            </div>
          </q-card-section>
        </q-card>
      </div>

      <div class="row q-col-gutter-md q-mb-md">
        <div v-for="tile in tiles" :key="tile.label" class="col-6 col-md-3">
          <q-card flat bordered>
            <q-card-section>
              <div class="text-caption qb-muted">{{ tile.label }}</div>
              <div class="text-h5 q-mt-xs">{{ tile.value }}</div>
            </q-card-section>
          </q-card>
        </div>
      </div>

      <div class="row q-col-gutter-md">
        <q-card flat bordered class="col-12 col-md-7">
          <q-card-section class="q-pb-none">
            <div class="text-caption qb-muted">{{ zhCN.overview.last24Hours }}</div>
          </q-card-section>

          <q-card-section>
            <!-- 图表用纯 DOM 画，不引图表库，保证单文件产物体积。 -->
            <div class="qb-bars">
              <div v-for="bucket in data.last24Hours" :key="bucket.hourUtc" class="qb-bar-group" :title="barTitle(bucket)">
                <div class="qb-bar qb-bar-ok" :style="{ height: barHeight(bucket.succeeded) }" />
                <div class="qb-bar qb-bar-fail" :style="{ height: barHeight(bucket.failed) }" />
              </div>
            </div>
            <div class="row text-caption qb-muted q-mt-xs">
              <div class="col">{{ zhCN.overview.chartFrom }}</div>
              <div class="col text-right">{{ zhCN.overview.chartTo }}</div>
            </div>
          </q-card-section>
        </q-card>

        <q-card flat bordered class="col-12 col-md-5">
          <q-card-section class="q-pb-none">
            <div class="text-caption qb-muted">{{ zhCN.overview.needsAttention }}</div>
          </q-card-section>

          <q-card-section v-if="data.needsAttention.length === 0" class="text-body2 qb-muted">
            {{ zhCN.overview.noAttention }}
          </q-card-section>

          <q-list v-else dense separator>
            <q-item v-for="(item, index) in data.needsAttention.slice(0, 8)" :key="index">
              <q-item-section avatar>
                <q-icon
                  :name="item.severity === 'error' ? mdiAlertCircleOutline : mdiAlertOutline"
                  :color="item.severity === 'error' ? 'red-7' : 'orange-8'"
                  size="20px"
                />
              </q-item-section>
              <q-item-section>
                <q-item-label class="qb-mono">{{ item.subject }}</q-item-label>
                <q-item-label caption>{{ item.message }}</q-item-label>
              </q-item-section>
            </q-item>
          </q-list>
        </q-card>
      </div>

      <q-card v-if="data.history" flat bordered class="q-mt-md">
        <q-card-section>
          <div class="text-caption qb-muted q-mb-sm">{{ zhCN.overview.history }}</div>
          <div class="row q-col-gutter-sm text-body2">
            <div class="col-6 col-md-3">
              <div class="text-caption qb-muted">{{ zhCN.overview.enqueued }}</div>
              <div class="qb-mono">{{ data.history.enqueued }}</div>
            </div>
            <div class="col-6 col-md-3">
              <div class="text-caption qb-muted">{{ zhCN.overview.flushed }}</div>
              <div class="qb-mono">{{ data.history.flushed }}</div>
            </div>
            <div class="col-6 col-md-3">
              <div class="text-caption qb-muted">{{ zhCN.overview.dropped }}</div>
              <div class="qb-mono">{{ data.history.dropped }}</div>
            </div>
            <div class="col-6 col-md-3">
              <div class="text-caption qb-muted">{{ zhCN.overview.failed }}</div>
              <div class="qb-mono">{{ data.history.failed }}</div>
            </div>
          </div>
        </q-card-section>
      </q-card>
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { mdiAlertCircleOutline, mdiAlertOutline, mdiRefresh } from '@mdi/js'

import { useResource } from '@/composables/useResource'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import type { HourlyExecutionCount, Overview } from '@/api/types'

const { data, error, loading, stale, updatedAt, reload } = useResource<Overview>(() => 'overview', {
  intervalMs: 5000,
})

const states = computed(() => data.value?.triggerStates)

const stateRows = computed(() => {
  const histogram = states.value
  const total = histogram
    ? histogram.normal + histogram.paused + histogram.blocked + histogram.error + histogram.complete
    : 0
  const ratio = (count: number) => (total === 0 ? 0 : count / total)

  return [
    { key: 'normal', label: zhCN.states.normal, count: histogram?.normal ?? 0, color: 'green-6', ratio: ratio(histogram?.normal ?? 0) },
    { key: 'paused', label: zhCN.states.paused, count: histogram?.paused ?? 0, color: 'amber-8', ratio: ratio(histogram?.paused ?? 0) },
    { key: 'blocked', label: zhCN.states.blocked, count: histogram?.blocked ?? 0, color: 'blue-grey-5', ratio: ratio(histogram?.blocked ?? 0) },
    { key: 'error', label: zhCN.states.error, count: histogram?.error ?? 0, color: 'red-7', ratio: ratio(histogram?.error ?? 0) },
    { key: 'complete', label: zhCN.states.complete, count: histogram?.complete ?? 0, color: 'grey-5', ratio: ratio(histogram?.complete ?? 0) },
  ]
})

const tiles = computed(() => [
  { label: zhCN.overview.jobs, value: data.value?.jobCount ?? 0 },
  { label: zhCN.overview.triggers, value: data.value?.triggerCount ?? 0 },
  { label: zhCN.overview.running, value: data.value?.runningCount ?? 0 },
  { label: zhCN.overview.jobsExecuted, value: data.value?.jobsExecuted ?? 0 },
])

const maxBucket = computed(() => {
  const buckets = data.value?.last24Hours ?? []
  return Math.max(1, ...buckets.map((bucket) => bucket.succeeded + bucket.failed))
})

function barHeight(count: number): string {
  if (count === 0) {
    return '0px'
  }

  const height = Math.round((count / maxBucket.value) * 100)
  return `${Math.max(4, height)}%`
}

function barTitle(bucket: HourlyExecutionCount): string {
  return `${formatDateTime(bucket.hourUtc)} · ${bucket.succeeded} ${zhCN.states.succeeded} / ${bucket.failed} ${zhCN.states.failed}`
}
</script>

<style lang="scss" scoped>
.qb-bars {
  display: flex;
  align-items: flex-end;
  gap: 3px;
  height: 120px;
}

.qb-bar-group {
  display: flex;
  flex: 1;
  align-items: flex-end;
  gap: 1px;
  height: 100%;
}

.qb-bar {
  flex: 1;
  min-height: 0;
  border-radius: 2px 2px 0 0;
  transition: height 200ms ease;
}

.qb-bar-ok {
  background: var(--q-positive);
}

.qb-bar-fail {
  background: var(--q-negative);
}
</style>
