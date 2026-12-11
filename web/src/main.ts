import { createApp } from 'vue'
import { Dialog, Dark, Notify, Quasar } from 'quasar'
import zhCN from 'quasar/lang/zh-CN'

// Quasar 组件内部默认会引用「Material 图标字体的名字」（warning、clear、arrow_drop_down…）。
// 本项目不引任何图标字体，如果不换图标集，这些名字会被当成文字直接渲染到页面上。
// Quasar 自带一份纯 SVG 的 mdi 图标集（@mdi/js 的 path），用它整体替换最省事，
// 也不需要额外的字体文件或 CDN。
import mdiIconSet from 'quasar/icon-set/svg-mdi-v7'

// 只引 Quasar 的基础样式（Sass 源文件），不引任何图标字体或 CDN 资源。
// 注意不是 'quasar/src/css/index.sass'：那个是全量样式，本项目按需引入了用到的组件，
// 理由与维护规则见该文件头部说明。
import './styles/quasar.sass'

// 项目自己的排版与状态语义（见文件头部说明）。
import './styles/quartzbox.scss'

import App from './App.vue'
import { router } from './router'

createApp(App)
  .use(Quasar, {
    plugins: { Dark, Notify, Dialog },
    lang: zhCN,
    config: {
      dark: 'auto',
      notify: { position: 'top-right', timeout: 3000 },
    },
    iconSet: mdiIconSet,
  })
  .use(router)
  .mount('#app')
