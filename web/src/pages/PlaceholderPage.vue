<template>
  <q-page class="q-pa-md">
    <div class="text-subtitle1 text-weight-medium q-mb-md">{{ title }}</div>

    <q-card flat bordered>
      <q-card-section>
        <div class="row items-center q-gutter-sm">
          <q-icon :name="mdiHammerWrench" size="20px" class="qb-muted" />
          <div class="text-subtitle2">{{ zhCN.placeholder.heading }}</div>
        </div>
        <div class="text-body2 qb-muted q-mt-sm">{{ zhCN.placeholder.body }}</div>
      </q-card-section>

      <template v-if="endpoints.length > 0">
        <q-separator />
        <q-card-section>
          <div class="text-caption qb-muted q-mb-xs">{{ zhCN.placeholder.endpoints }}</div>
          <div v-for="endpoint in endpoints" :key="endpoint" class="qb-mono">{{ endpoint }}</div>
        </q-card-section>
      </template>
    </q-card>
  </q-page>
</template>

<script setup lang="ts">
import { mdiHammerWrench } from '@mdi/js'

import { zhCN } from '@/i18n/zh-CN'

defineProps<{ title: string; endpoints: string[] }>()
</script>
