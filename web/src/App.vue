<template>
  <q-layout view="hHh Lpr lFf" class="qb-layout">
    <q-header elevated class="qb-header">
      <q-toolbar>
        <q-btn
          flat
          dense
          round
          :icon="mdiMenu"
          :aria-label="drawerOpen ? zhCN.app.close : zhCN.nav.overview"
          @click="drawerOpen = !drawerOpen"
        />

        <q-toolbar-title class="qb-title">
          {{ title }}
          <q-badge v-if="readOnly" color="amber-8" class="q-ml-sm" :label="zhCN.app.readonly" />
        </q-toolbar-title>

        <slot name="toolbar" />

        <q-btn-dropdown
          flat
          dense
          no-caps
          :icon="mdiThemeLightDark"
          :dropdown-icon="mdiChevronDown"
          :aria-label="zhCN.app.theme"
        >
          <q-list dense>
            <q-item v-for="option in themeOptions" :key="option.value" clickable v-close-popup @click="themeMode = option.value">
              <q-item-section>{{ option.label }}</q-item-section>
              <q-item-section side v-if="themeMode === option.value">
                <q-icon :name="mdiCheck" size="16px" />
              </q-item-section>
            </q-item>
          </q-list>
        </q-btn-dropdown>
      </q-toolbar>
    </q-header>

    <q-drawer v-model="drawerOpen" show-if-above bordered :width="220" class="qb-drawer">
      <q-list padding>
        <q-item
          v-for="item in navItems"
          :key="item.path"
          clickable
          :to="item.path"
          exact
          active-class="qb-nav-active"
          class="qb-nav-item"
        >
          <q-item-section avatar>
            <q-icon :name="item.icon" size="20px" />
          </q-item-section>
          <q-item-section>{{ item.label }}</q-item-section>
        </q-item>
      </q-list>
    </q-drawer>

    <q-page-container>
      <router-view />
    </q-page-container>
  </q-layout>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { mdiCheck, mdiChevronDown, mdiMenu, mdiThemeLightDark } from '@mdi/js'

import { navItems } from '@/router'
import { zhCN } from '@/i18n/zh-CN'
import { useTheme } from '@/composables/useTheme'
import { api } from '@/api/client'
import type { Meta } from '@/api/types'

const drawerOpen = ref(false)
const title = ref<string>(zhCN.app.title)
const readOnly = ref(false)
const themeMode = useTheme()

const themeOptions = [
  { value: 'auto' as const, label: zhCN.app.themeAuto },
  { value: 'light' as const, label: zhCN.app.themeLight },
  { value: 'dark' as const, label: zhCN.app.themeDark },
]

onMounted(async () => {
  try {
    const meta = await api.get<Meta>('meta')
    title.value = meta.title || zhCN.app.title
    readOnly.value = meta.readOnly
  } catch {
    // 拿不到 meta 时不影响页面渲染，标题用默认值。
  }
})
</script>

<style lang="scss">
/* 排版、字体、状态语义与可访问性统一在 src/styles/quartzbox.scss，这里只留布局相关的部分。 */

.qb-header .qb-title {
  font-size: 1rem;
  font-weight: 600;
  display: flex;
  align-items: center;
}

.qb-nav-item {
  border-radius: 8px;
  min-height: 40px;
}

.qb-nav-active {
  background: var(--q-primary);
  color: white;
}
</style>
