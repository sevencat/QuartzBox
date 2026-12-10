<template>
  <q-page class="q-pa-md">
    <div class="row items-center q-gutter-sm q-mb-md">
      <div class="text-subtitle1 text-weight-medium">{{ zhCN.nav.diagnostics }}</div>
      <q-space />
      <q-btn flat dense no-caps :icon="mdiRefresh" :label="zhCN.app.refresh" :loading="loadingDiagnosis" @click="reload" />
    </div>

    <q-card flat bordered class="q-mb-md">
      <q-card-section>
        <div class="text-caption qb-muted q-mb-sm">{{ zhCN.diagnostics.picker }}</div>
        <div class="row q-col-gutter-sm items-center">
          <div class="col-12 col-sm-5">
            <q-select
              v-model="selectedGroup"
              :options="groupOptions"
              :loading="loadingTriggers"
              dense
              outlined
              emit-value
              map-options
              :label="zhCN.diagnostics.group"
              @update:model-value="onGroupChange"
            />
          </div>
          <div class="col-12 col-sm-5">
            <q-select
              v-model="selectedName"
              :options="nameOptions"
              dense
              outlined
              emit-value
              map-options
              :label="zhCN.diagnostics.trigger"
              :disable="groupOptions.length === 0"
              @update:model-value="onTriggerChange"
            />
          </div>
          <div class="col-12 col-sm-2">
            <q-btn
              unelevated
              no-caps
              class="full-width"
              color="primary"
              :label="zhCN.diagnostics.run"
              :disable="!selectedName"
              :loading="loadingDiagnosis"
              @click="runDiagnosis"
            />
          </div>
        </div>

        <div v-if="triggerError" class="text-caption text-negative q-mt-sm">{{ triggerError }}</div>
      </q-card-section>
    </q-card>

    <q-banner v-if="diagnosisError" class="bg-red-1 text-red-9 q-mb-md" dense>
      <template #avatar>
        <q-icon :name="mdiAlertCircleOutline" color="red-8" />
      </template>
      {{ diagnosisError }}
      <template #action>
        <q-btn flat dense no-caps :label="zhCN.app.retry" @click="runDiagnosis" />
      </template>
    </q-banner>

    <q-skeleton v-if="loadingDiagnosis && !diagnosis" type="rect" height="220px" />

    <template v-else-if="diagnosis">
      <q-card flat bordered class="q-mb-md">
        <q-card-section>
          <div class="row items-center q-gutter-sm">
            <q-icon :name="verdictIcon" :class="levelClass(verdictLevel)" size="28px" />
            <div>
              <div class="text-subtitle1 text-weight-medium">{{ verdictLabel }}</div>
              <div class="text-caption qb-muted">
                <span class="qb-mono">{{ diagnosis.group }}.{{ diagnosis.name }}</span>
                · {{ zhCN.diagnostics.job }} <span class="qb-mono">{{ diagnosis.jobGroup }}.{{ diagnosis.jobName }}</span>
                · {{ zhCN.diagnostics.state }} {{ diagnosis.state }}
              </div>
            </div>
          </div>

          <div class="text-body2 q-mt-sm">
            <template v-if="diagnosis.nextFireTimeUtc">
              {{ zhCN.diagnostics.nextFire }}：{{ formatDateTime(diagnosis.nextFireTimeUtc) }}
            </template>
            <template v-else>{{ zhCN.diagnostics.neverFires }}</template>
            <span class="qb-muted"> · {{ zhCN.diagnostics.serverTime }} {{ formatDateTime(diagnosis.serverTimeUtc) }}</span>
          </div>
        </q-card-section>
      </q-card>

      <q-list bordered separator class="qb-rounded">
        <q-item v-for="check in diagnosis.checks" :key="check.code" class="q-py-md">
          <q-item-section avatar top>
            <q-icon
              :name="levelIcon(check.level)"
              :class="levelClass(check.level)"
              size="22px"
            />
          </q-item-section>

          <q-item-section>
            <q-item-label class="text-weight-medium">{{ check.title }}</q-item-label>
            <q-item-label caption class="qb-muted">{{ check.detail }}</q-item-label>
          </q-item-section>

          <q-item-section side top v-if="check.fix && !meta?.readOnly">
            <q-btn
              flat
              dense
              no-caps
              color="primary"
              :label="fixLabel(check.fix)"
              :loading="fixing === check.code"
              @click="applyFix(check)"
            />
          </q-item-section>

          <q-item-section side top v-else-if="check.fix">
            <q-chip dense color="amber-2" text-color="amber-10" :label="zhCN.app.readonly" />
          </q-item-section>
        </q-item>
      </q-list>
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useQuasar } from 'quasar'
import { mdiAlertCircleOutline, mdiRefresh } from '@mdi/js'

import { api } from '@/api/client'
import type { Meta, Paged, TriggerSummary } from '@/api/types'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'
import { levelClass, levelIcon } from '@/theme/status'
import type { Level } from '@/theme/status'

interface DiagnosticCheck {
  level: 'ok' | 'info' | 'warn' | 'block' | 'unknown'
  code: string
  title: string
  detail: string
  fix?: string | null
}

interface TriggerDiagnostics {
  name: string
  group: string
  jobName: string
  jobGroup: string
  state: string
  verdict: 'firing' | 'attention' | 'blocked'
  nextFireTimeUtc?: string | null
  serverTimeUtc: string
  checks: DiagnosticCheck[]
}

const $q = useQuasar()

const meta = ref<Meta | null>(null)
const triggers = ref<TriggerSummary[]>([])
const loadingTriggers = ref(false)
const triggerError = ref<string | null>(null)

const selectedGroup = ref<string | null>(null)
const selectedName = ref<string | null>(null)

const diagnosis = ref<TriggerDiagnostics | null>(null)
const diagnosisError = ref<string | null>(null)
const loadingDiagnosis = ref(false)
const fixing = ref<string | null>(null)

const groupOptions = computed(() => [...new Set(triggers.value.map((item) => item.group))].sort())

const nameOptions = computed(() =>
  triggers.value
    .filter((item) => item.group === selectedGroup.value)
    .map((item) => ({ label: `${item.name} · ${item.state}`, value: item.name })),
)

const verdictLabel = computed(() => {
  switch (diagnosis.value?.verdict) {
    case 'firing':
      return zhCN.diagnostics.verdictFiring
    case 'attention':
      return zhCN.diagnostics.verdictAttention
    case 'blocked':
      return zhCN.diagnostics.verdictBlocked
    default:
      return ''
  }
})

/** 汇总判定复用同一套级别语义：firing=ok / attention=warn / blocked=block。 */
const verdictLevel = computed<Level>(() => {
  switch (diagnosis.value?.verdict) {
    case 'firing':
      return 'ok'
    case 'attention':
      return 'warn'
    case 'blocked':
      return 'block'
    default:
      return 'unknown'
  }
})

const verdictIcon = computed(() => levelIcon(verdictLevel.value))

function fixLabel(fix: string): string {
  switch (fix) {
    case 'resume-trigger':
      return zhCN.diagnostics.fix.resumeTrigger
    case 'resume-trigger-group':
      return zhCN.diagnostics.fix.resumeTriggerGroup
    case 'resume-job-group':
      return zhCN.diagnostics.fix.resumeJobGroup
    case 'reset-error':
      return zhCN.diagnostics.fix.resetError
    case 'start-scheduler':
      return zhCN.diagnostics.fix.startScheduler
    default:
      return zhCN.diagnostics.fix.unknown
  }
}

async function loadTriggers(): Promise<void> {
  loadingTriggers.value = true
  triggerError.value = null

  try {
    const page = await api.get<Paged<TriggerSummary>>('triggers?pageSize=200')

    // 只按组+名称定位即可，诊断端点自己去拿状态。
    triggers.value = page.items
    selectedGroup.value = page.items[0]?.group ?? null
    selectedName.value = page.items[0]?.name ?? null
  } catch (exception) {
    triggerError.value = exception instanceof Error ? exception.message : String(exception)
  } finally {
    loadingTriggers.value = false
  }
}

function onGroupChange(): void {
  selectedName.value = nameOptions.value[0]?.value ?? null
}

function onTriggerChange(): void {
  diagnosis.value = null
  diagnosisError.value = null
}

async function runDiagnosis(): Promise<void> {
  if (!selectedName.value || !selectedGroup.value) {
    return
  }

  loadingDiagnosis.value = true
  diagnosisError.value = null

  try {
    diagnosis.value = await api.get<TriggerDiagnostics>(
      `diagnostics/trigger?name=${encodeURIComponent(selectedName.value)}&group=${encodeURIComponent(selectedGroup.value)}`,
    )
  } catch (exception) {
    diagnosis.value = null
    diagnosisError.value = exception instanceof Error ? exception.message : String(exception)
  } finally {
    loadingDiagnosis.value = false
  }
}

async function applyFix(check: DiagnosticCheck): Promise<void> {
  if (!check.fix || !selectedName.value || !selectedGroup.value) {
    return
  }

  fixing.value = check.code

  try {
    const target = { name: selectedName.value, group: selectedGroup.value }

    switch (check.fix) {
      case 'resume-trigger':
        await api.post('triggers/actions/resume', target)
        break
      case 'resume-trigger-group':
        await api.post('triggers/actions/resume', { group: selectedGroup.value })
        break
      case 'resume-job-group':
        await api.post('jobs/actions/resume', { group: diagnosis.value?.jobGroup })
        break
      case 'reset-error':
        await api.post('triggers/actions/reset-error', target)
        break
      case 'start-scheduler':
        await api.post('scheduler/start')
        break
      default:
        return
    }

    $q.notify({ type: 'positive', message: zhCN.diagnostics.fixed })
    await runDiagnosis()
  } catch (exception) {
    $q.notify({
      type: 'negative',
      message: exception instanceof Error ? exception.message : String(exception),
    })
  } finally {
    fixing.value = null
  }
}

function reload(): void {
  void runDiagnosis()
}

onMounted(async () => {
  meta.value = await api.get<Meta>('meta').catch(() => null)
  await loadTriggers()

  if (selectedName.value) {
    await runDiagnosis()
  }
})

defineExpose({ reload })
</script>
