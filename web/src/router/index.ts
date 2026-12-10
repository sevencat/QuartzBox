import { createRouter, createWebHashHistory } from 'vue-router'
import type { RouteRecordRaw } from 'vue-router'
import type { Component } from 'vue'
import {
  mdiCalendarClock,
  mdiChartBoxOutline,
  mdiClockOutline,
  mdiCogOutline,
  mdiHistory,
  mdiPlayCircleOutline,
  mdiStethoscope,
  mdiTextBoxOutline,
  mdiViewDashboardOutline,
} from '@mdi/js'

import OverviewPage from '@/pages/OverviewPage.vue'
import JobsPage from '@/pages/JobsPage.vue'
import TriggersPage from '@/pages/TriggersPage.vue'
import HistoryPage from '@/pages/HistoryPage.vue'
import RunningPage from '@/pages/RunningPage.vue'
import CalendarsPage from '@/pages/CalendarsPage.vue'
import DiagnosticsPage from '@/pages/DiagnosticsPage.vue'
import AgendaPage from '@/pages/AgendaPage.vue'
import ActionsPage from '@/pages/ActionsPage.vue'
import { zhCN } from '@/i18n/zh-CN'

/** 导航项：路由表与侧边栏共用一份定义，避免两处漂移。 */
export interface NavItem {
  path: string
  label: string
  icon: string
  component: Component
}

export const navItems: NavItem[] = [
  { path: '/', label: zhCN.nav.overview, icon: mdiViewDashboardOutline, component: OverviewPage },
  { path: '/jobs', label: zhCN.nav.jobs, icon: mdiChartBoxOutline, component: JobsPage },
  { path: '/triggers', label: zhCN.nav.triggers, icon: mdiClockOutline, component: TriggersPage },
  { path: '/history', label: zhCN.nav.history, icon: mdiHistory, component: HistoryPage },
  { path: '/running', label: zhCN.nav.running, icon: mdiPlayCircleOutline, component: RunningPage },
  { path: '/calendars', label: zhCN.nav.calendars, icon: mdiCalendarClock, component: CalendarsPage },
  { path: '/agenda', label: zhCN.nav.agenda, icon: mdiTextBoxOutline, component: AgendaPage },
  { path: '/diagnostics', label: zhCN.nav.diagnostics, icon: mdiStethoscope, component: DiagnosticsPage },
  { path: '/actions', label: zhCN.nav.actions, icon: mdiCogOutline, component: ActionsPage },
]

const routes: RouteRecordRaw[] = [
  ...navItems.map<RouteRecordRaw>((item) => ({
    path: item.path,
    name: item.path === '/' ? 'overview' : item.path.slice(1),
    component: item.component,
    meta: { title: item.label },
  })),
  { path: '/:pathMatch(.*)*', redirect: '/' },
]

export const router = createRouter({
  // hash 模式：页面只要挂在 `{prefix}/` 下即可，不依赖服务端 SPA 回退。
  history: createWebHashHistory(),
  routes,
})

router.afterEach((to) => {
  const title = (to.meta.title as string | undefined) ?? zhCN.nav.overview
  document.title = `${title} · ${zhCN.app.title}`
})
