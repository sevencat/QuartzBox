<template>
  <q-dialog v-model="open" persistent :maximized="$q.screen.lt.sm">
    <q-card class="qb-dialog">
      <q-card-section class="row items-center q-pb-none">
        <div class="text-subtitle1 text-weight-medium">{{ zhCN.createJob.title }}</div>
        <q-space />
        <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="close" />
      </q-card-section>

      <q-stepper v-model="step" vertical flat animated>
        <q-step :name="1" :title="zhCN.createJob.stepType" :done="step > 1" icon="1">
          <q-select
            v-model="selectedType"
            :options="typeOptions"
            option-label="label"
            option-value="value"
            emit-value
            map-options
            dense
            outlined
            :label="zhCN.createJob.jobType"
            @update:model-value="onTypeChange"
          />

          <div v-if="descriptor?.description" class="text-caption qb-muted q-mt-sm">
            {{ descriptor.description }}
          </div>

          <div class="row q-col-gutter-sm q-mt-sm">
            <div class="col-12 col-sm-6">
              <q-input v-model="name" dense outlined :label="zhCN.createJob.name" :hint="zhCN.createJob.nameHint" />
            </div>
            <div class="col-12 col-sm-6">
              <q-input v-model="group" dense outlined :label="zhCN.createJob.group" :hint="zhCN.createJob.groupHint" />
            </div>
          </div>

          <div class="row q-mt-md">
            <q-space />
            <q-btn
              unelevated
              no-caps
              color="primary"
              :label="zhCN.createJob.next"
              :disable="!selectedType"
              @click="step = 2"
            />
          </div>
        </q-step>

        <q-step :name="2" :title="zhCN.createJob.stepParameters" :done="step > 2" icon="2">
          <div v-if="parameters.length === 0" class="text-body2 qb-muted">
            {{ zhCN.createJob.noParameters }}
          </div>

          <template v-else>
            <div v-for="parameter in parameters" :key="parameter.key" class="q-mb-sm">
              <q-input
                v-if="parameter.typeName !== 'bool'"
                v-model="values[parameter.key]"
                dense
                outlined
                :type="parameter.secret ? 'password' : parameter.typeName === 'int' || parameter.typeName === 'long' || parameter.typeName === 'double' ? 'number' : 'text'"
                :label="label(parameter)"
                :hint="parameter.description ?? undefined"
                :error="!!errors[parameter.key]"
                :error-message="errors[parameter.key]"
              />
              <q-toggle
                v-else
                v-model="boolValues[parameter.key]"
                dense
                :label="label(parameter)"
              />
            </div>
          </template>

          <div class="row q-mt-md q-gutter-sm">
            <q-btn flat no-caps :label="zhCN.createJob.back" @click="step = 1" />
            <q-space />
            <q-btn unelevated no-caps color="primary" :label="zhCN.createJob.next" @click="validateAndAdvance" />
          </div>
        </q-step>

        <q-step :name="3" :title="zhCN.createJob.stepSchedule" icon="3">
          <q-select
            v-model="scheduleKind"
            :options="scheduleOptions"
            emit-value
            map-options
            dense
            outlined
            :label="zhCN.createJob.scheduleKind"
          />

          <q-input
            v-if="scheduleKind === 'cron'"
            v-model="cron"
            dense
            outlined
            class="q-mt-sm"
            :label="zhCN.createJob.cron"
            :hint="zhCN.createJob.cronHint"
            :error="!!cronError"
            :error-message="cronError ?? undefined"
            @update:model-value="previewCron"
          />

          <q-input
            v-if="scheduleKind === 'simple'"
            v-model.number="intervalSeconds"
            dense
            outlined
            type="number"
            class="q-mt-sm"
            :label="zhCN.createJob.intervalSeconds"
          />

          <q-input
            v-if="scheduleKind === 'once'"
            v-model="runAt"
            dense
            outlined
            type="datetime-local"
            class="q-mt-sm"
            :label="zhCN.createJob.runAt"
          />

          <div v-if="scheduleKind === 'cron' && cronPreview.length > 0" class="q-mt-sm">
            <div class="text-caption qb-muted">{{ zhCN.createJob.preview }}</div>
            <div v-for="time in cronPreview" :key="time" class="text-caption qb-mono">
              {{ formatDateTime(time) }}
            </div>
          </div>

          <div v-if="scheduleKind === 'none'" class="text-caption qb-muted q-mt-sm">
            {{ zhCN.createJob.durableHint }}
          </div>

          <q-banner v-if="error" dense class="bg-red-1 text-red-9 q-mt-md">
            {{ error }}
          </q-banner>

          <div class="row q-mt-md q-gutter-sm">
            <q-btn flat no-caps :label="zhCN.createJob.back" @click="step = 2" />
            <q-space />
            <q-btn
              unelevated
              no-caps
              color="primary"
              :label="zhCN.createJob.create"
              :loading="submitting"
              @click="submit"
            />
          </div>
        </q-step>
      </q-stepper>
    </q-card>
  </q-dialog>
</template>

<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { useQuasar } from 'quasar'
import { mdiClose } from '@mdi/js'

import { api } from '@/api/client'
import type { JobParameterDescriptor, JobTypeDescriptor, ScheduleSpec } from '@/api/types'
import { formatDateTime } from '@/composables/useFormat'
import { zhCN } from '@/i18n/zh-CN'

const props = defineProps<{ modelValue: boolean; types: JobTypeDescriptor[] }>()
const emit = defineEmits<{ 'update:modelValue': [boolean]; created: [] }>()

const $q = useQuasar()

const open = computed({
  get: () => props.modelValue,
  set: (value: boolean) => emit('update:modelValue', value),
})

const step = ref(1)
const selectedType = ref<string | null>(null)
const name = ref('')
const group = ref('')
const values = reactive<Record<string, string>>({})
const boolValues = reactive<Record<string, boolean>>({})
const errors = reactive<Record<string, string>>({})

const scheduleKind = ref<'none' | 'cron' | 'simple' | 'once'>('cron')
const cron = ref('0 0 2 * * ?')
const cronError = ref<string | null>(null)
const cronPreview = ref<string[]>([])
const intervalSeconds = ref(60)
const runAt = ref('')

const submitting = ref(false)
const error = ref<string | null>(null)

const typeOptions = computed(() =>
  props.types.map((item) => ({
    label: `${item.name}（${item.group}）`,
    value: item.jobType,
  })),
)

const descriptor = computed(() => props.types.find((item) => item.jobType === selectedType.value) ?? null)
const parameters = computed(() => descriptor.value?.parameters ?? [])

const scheduleOptions = [
  { label: zhCN.createJob.scheduleNone, value: 'none' },
  { label: zhCN.createJob.scheduleCron, value: 'cron' },
  { label: zhCN.createJob.scheduleSimple, value: 'simple' },
  { label: zhCN.createJob.scheduleOnce, value: 'once' },
]

function label(parameter: JobParameterDescriptor): string {
  return parameter.required ? `${parameter.key} *` : parameter.key
}

function onTypeChange(): void {
  // 换类型时清掉上一份参数，避免把 A 的字段带到 B。
  for (const key of Object.keys(values)) {
    delete values[key]
  }

  for (const key of Object.keys(boolValues)) {
    delete boolValues[key]
  }

  for (const key of Object.keys(errors)) {
    delete errors[key]
  }

  const current = descriptor.value

  if (!current) {
    return
  }

  name.value = current.name
  group.value = current.group

  for (const parameter of current.parameters) {
    if (parameter.typeName === 'bool') {
      boolValues[parameter.key] = parameter.defaultValue === 'true'
    } else {
      values[parameter.key] = parameter.defaultValue ?? ''
    }
  }

  void previewCron()
}

async function previewCron(): Promise<void> {
  cronPreview.value = []
  cronError.value = null

  if (scheduleKind.value !== 'cron' || !cron.value.trim()) {
    return
  }

  try {
    const result = await api.get<{ fireTimes: string[] }>(
      `cron/preview?count=5&expression=${encodeURIComponent(cron.value)}`,
    )
    cronPreview.value = result.fireTimes

    if (result.fireTimes.length === 0) {
      cronError.value = zhCN.createJob.neverFires
    }
  } catch (exception) {
    cronError.value = exception instanceof Error ? exception.message : String(exception)
  }
}

function validateAndAdvance(): void {
  for (const key of Object.keys(errors)) {
    delete errors[key]
  }

  let valid = true

  for (const parameter of parameters.value) {
    const isBool = parameter.typeName === 'bool'
    const raw = isBool ? String(boolValues[parameter.key]) : (values[parameter.key] ?? '').trim()

    if (parameter.required && raw === '') {
      errors[parameter.key] = zhCN.createJob.required
      valid = false
      continue
    }

    if (raw !== '' && ['int', 'long', 'double'].includes(parameter.typeName) && Number.isNaN(Number(raw))) {
      errors[parameter.key] = zhCN.createJob.notANumber
      valid = false
    }
  }

  if (valid) {
    step.value = 3
    void previewCron()
  }
}

function buildSchedule(): ScheduleSpec | null {
  switch (scheduleKind.value) {
    case 'cron':
      return { kind: 'cron', cron: cron.value.trim() }
    case 'simple':
      return { kind: 'simple', intervalSeconds: intervalSeconds.value, repeatCount: -1 }
    case 'once':
      return {
        kind: 'once',
        runAtUtc: runAt.value ? new Date(runAt.value).toISOString() : new Date(Date.now() + 60_000).toISOString(),
      }
    default:
      return null
  }
}

function buildData(): Record<string, string> {
  const result: Record<string, string> = {}

  for (const parameter of parameters.value) {
    if (parameter.typeName === 'bool') {
      // 布尔总是明确发送，避免「没勾」和「没填」在语义上混淆。
      result[parameter.key] = boolValues[parameter.key] ? 'true' : 'false'
      continue
    }

    const raw = (values[parameter.key] ?? '').trim()

    if (raw !== '') {
      result[parameter.key] = raw
    }
  }

  return result
}

async function submit(): Promise<void> {
  if (!selectedType.value) {
    return
  }

  if (scheduleKind.value === 'cron' && cronError.value) {
    error.value = cronError.value
    return
  }

  submitting.value = true
  error.value = null

  try {
    await api.post('jobs', {
      jobType: selectedType.value,
      name: name.value.trim() || undefined,
      group: group.value.trim() || undefined,
      data: buildData(),
      schedule: buildSchedule() ?? undefined,
    })

    $q.notify({ type: 'positive', message: zhCN.createJob.created })
    emit('created')
    close()
  } catch (exception) {
    error.value = exception instanceof Error ? exception.message : String(exception)
  } finally {
    submitting.value = false
  }
}

function close(): void {
  open.value = false
}

watch(open, (value) => {
  if (!value) {
    step.value = 1
    error.value = null
  }
})
</script>

<style lang="scss" scoped>
.qb-dialog {
  width: 640px;
  max-width: 95vw;
}
</style>
