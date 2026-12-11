<template>
  <q-dialog v-model="open" persistent>
    <q-card class="qb-dialog">
      <q-card-section class="row items-center q-pb-none">
        <div class="text-subtitle1 text-weight-medium">
          {{ isEdit ? zhCN.calendar.edit : zhCN.calendar.create }}
        </div>
        <q-space />
        <q-btn flat dense round :icon="mdiClose" :aria-label="zhCN.app.close" @click="close" />
      </q-card-section>

      <q-card-section class="q-gutter-sm">
        <div class="row q-col-gutter-sm">
          <div class="col-12 col-sm-6">
            <q-input v-model="form.name" dense outlined :label="zhCN.calendar.name" :disable="isEdit" />
          </div>
          <div class="col-12 col-sm-6">
            <q-select
              v-model="form.kind"
              :options="kindOptions"
              emit-value
              map-options
              dense
              outlined
              :label="zhCN.calendar.kind"
              :disable="isEdit"
            />
          </div>
        </div>

        <q-input v-model="form.description" dense outlined :label="zhCN.calendar.description" />

        <q-input v-model="form.timeZone" dense outlined :label="zhCN.calendar.timeZone" :hint="zhCN.calendar.timeZoneHint" />

        <q-input
          v-if="form.kind === 'holiday' || form.kind === 'annual'"
          v-model="datesText"
          dense
          outlined
          type="textarea"
          autogrow
          :label="zhCN.calendar.dates"
          :hint="form.kind === 'annual' ? zhCN.calendar.annualHint : zhCN.calendar.datesHint"
        />

        <q-select
          v-if="form.kind === 'weekly'"
          v-model="form.weekdays"
          :options="weekdayOptions"
          emit-value
          map-options
          multiple
          use-chips
          dense
          outlined
          :label="zhCN.calendar.weekdays"
        />

        <q-select
          v-if="form.kind === 'monthly'"
          v-model="form.days"
          :options="dayOptions"
          emit-value
          map-options
          multiple
          use-chips
          dense
          outlined
          :label="zhCN.calendar.days"
        />

        <q-input
          v-if="form.kind === 'cron'"
          v-model="form.cron"
          dense
          outlined
          :label="zhCN.calendar.cron"
          hint="例如 0 0 9-17 ? * MON-FRI"
        />

        <q-toggle v-if="!isEdit" v-model="form.replace" dense :label="zhCN.calendar.replace" />

        <div v-if="isEdit && usedByCount > 0" class="text-caption text-orange-8">
          {{ zhCN.calendar.affected.replace('{count}', String(usedByCount)) }}
        </div>

        <q-banner v-if="error" dense class="bg-red-1 text-red-9">{{ error }}</q-banner>
      </q-card-section>

      <q-card-actions align="right">
        <q-btn flat no-caps :label="zhCN.app.close" @click="close" />
        <q-btn
          unelevated
          no-caps
          color="primary"
          :label="zhCN.calendar.save"
          :loading="submitting"
          @click="submit"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { useQuasar } from 'quasar'
import { mdiClose } from '@mdi/js'

import { api } from '@/api/client'
import type { CalendarDetail, CalendarKind } from '@/api/types'
import { zhCN } from '@/i18n/zh-CN'

const props = defineProps<{ modelValue: boolean; existing: CalendarDetail | null }>()
const emit = defineEmits<{ 'update:modelValue': [boolean]; saved: []; deleted: [] }>()

const $q = useQuasar()

const open = computed({
  get: () => props.modelValue,
  set: (value: boolean) => emit('update:modelValue', value),
})

const isEdit = computed(() => props.existing !== null)
const usedByCount = computed(() => props.existing?.usedByTriggers.length ?? 0)

const form = reactive({
  name: '',
  kind: 'holiday' as CalendarKind,
  description: '',
  timeZone: '',
  cron: '',
  weekdays: [] as string[],
  days: [] as number[],
  replace: false,
})

const datesText = ref('')
const submitting = ref(false)
const error = ref<string | null>(null)

const kindOptions = [
  { label: zhCN.calendar.kindHoliday, value: 'holiday' },
  { label: zhCN.calendar.kindAnnual, value: 'annual' },
  { label: zhCN.calendar.kindWeekly, value: 'weekly' },
  { label: zhCN.calendar.kindMonthly, value: 'monthly' },
  { label: zhCN.calendar.kindCron, value: 'cron' },
]

const weekdayOptions = [
  { label: '周一', value: 'Monday' },
  { label: '周二', value: 'Tuesday' },
  { label: '周三', value: 'Wednesday' },
  { label: '周四', value: 'Thursday' },
  { label: '周五', value: 'Friday' },
  { label: '周六', value: 'Saturday' },
  { label: '周日', value: 'Sunday' },
]

const dayOptions = Array.from({ length: 31 }, (_, index) => index + 1)

watch(
  () => props.modelValue,
  (value) => {
    if (!value) {
      return
    }

    error.value = null

    const existing = props.existing

    form.name = existing?.name ?? ''
    form.kind = (existing?.kind as CalendarKind | undefined) ?? 'holiday'
    form.description = existing?.description ?? ''
    form.timeZone = existing?.timeZone ?? ''
    form.cron = existing?.cron ?? ''
    form.weekdays = existing?.weekdays ?? []
    form.days = existing?.days ?? []
    form.replace = false

    datesText.value = (existing?.dates ?? []).join('\n')
  },
)

function parseDates(): string[] {
  return datesText.value
    .split(/[\s,;]+/)
    .map((item) => item.trim())
    .filter((item) => item.length > 0)
}

async function submit(): Promise<void> {
  if (!form.name.trim()) {
    error.value = zhCN.calendar.name
    return
  }

  submitting.value = true
  error.value = null

  try {
    const payload: Record<string, unknown> = {
      name: form.name.trim(),
      kind: form.kind,
      description: form.description.trim() || null,
      timeZone: form.timeZone.trim() || null,
      replace: form.replace || isEdit.value,
    }

    if (form.kind === 'holiday' || form.kind === 'annual') {
      payload.dates = parseDates()
    } else if (form.kind === 'weekly') {
      payload.weekdays = form.weekdays
    } else if (form.kind === 'monthly') {
      payload.days = form.days
    } else {
      payload.cron = form.cron.trim()
    }

    await api.post('calendars', payload)

    $q.notify({ type: 'positive', message: zhCN.calendar.created })
    emit('saved')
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
</script>

<style lang="scss" scoped>
.qb-dialog {
  width: 560px;
  max-width: 95vw;
}
</style>
