# Dashboard 视觉与交互约定

前端代码在 `web/`，构建产物是 `src/QuartzBox/WebUI/index.html.gz`（内嵌进 DLL）。
这份文档定的是**跨页面的公共规则**，新加页面按它写，评审也按它看。

## 1. 资源约束（硬性）

- **不引图标字体**：所有图标来自 `@mdi/js` 的 SVG path。Quasar 组件自带的默认图标名
  （`arrow_drop_down` 之类）在 `src/main.ts` 里通过 `$q.iconSet.arrow.dropdown` 覆盖过了。
  新组件如果出现图标名被当文字渲染，说明它引了别的图标名，补到同一个覆盖里。
- **不引外部字体/CDN**：字体只用系统栈（`src/styles/quartzbox.scss` 的 `body`）；
  产物里不得出现 `fonts.googleapis`、`<script src=`、`<link rel="stylesheet"` 之类的外部引用。
- **不引图表库**：24 小时柱状图与状态直方图用纯 CSS/SVG 画，控制单文件体积。
- **单文件产物**：`vite-plugin-singlefile` + `assetsInlineLimit: Infinity`，产物只有一个 `index.html`。
- **Quasar 样式按需引入**：`src/main.ts` 引的是 `src/styles/quasar.sass`，不是 `quasar/src/css/index.sass`。
  `@quasar/vite-plugin` 只对 **JS** 做 tree-shaking（按模板标签自动 import 组件），**不会裁 CSS**；
  全量 `index.sass` 会把 q-tree / q-carousel / q-slider 等从没用过的组件样式一起打进来，
  实测多出约 63 KB（gzip 约 11 KB）。

**新增用到的 Quasar 组件时，必须把它的 `.sass` 加进 `web/src/styles/quasar.sass` 的组件清单。**
漏加的后果是「功能正常但样式缺失」（抽屉没遮罩、卡片没圆角），不会报编译错误。
几个组件的样式归属容易搞错：

| 用到 | 实际样式在 |
|---|---|
| `q-drawer` / `q-header` / `q-footer` / `q-page` / `q-page-container` | `components/layout/QLayout.sass` |
| `q-list` | `components/item/QItem.sass` |
| `q-space` | `components/space/QSpace.sass` |
| `q-select` 的下拉列表 | 还需要 `components/virtual-scroll/QVirtualScroll.sass` |

当前体积约 634 KB / gzip 187 KB（预算 700 KB / gzip 200 KB，余量约 66 KB）。
超预算时先查是不是误引了大依赖或漏裁了组件样式，再考虑别的办法，不要直接放宽这条线。

## 2. 排版

| 用途 | 写法 |
|---|---|
| 等宽（key、cron、ID、version） | `class="qb-mono"` |
| 次要说明文字 | `class="qb-muted"` |
| 分组标题（按小时/按天） | `class="qb-group-header"` |
| 选中行 | `class="qb-row-selected"` |
| 危险卡片（逾期、失败集中区） | `class="qb-danger-card"` |

`qb-muted` 用两层 RGBA 而非 Quasar 的 `text-grey-7`：后者在深色模式下对比度不足 4.5:1。
**不要在页面里直接写 `text-grey-7`**，用 `qb-muted`。

时间显示统一走 `src/composables/useFormat.ts`：

- `formatDateTime` — 完整日期时间
- `formatClock` — 只到分钟
- `formatHour` — 分组标题（今天只显示时间）
- `formatDuration(seconds)` / `formatMilliseconds(ms)` — 紧凑时长

后端一律返回 UTC，界面按浏览器本地时区显示。

## 3. 状态语义（固定，不要改色）

统一走 `src/theme/status.ts` 的 `levelIcon / levelClass / levelColor`：

| 级别 | 含义 | 颜色 |
|---|---|---|
| `ok` | 正常、成功、会触发 | 绿 `--q-positive` |
| `info` | 仅供参考（正在执行、未设执行组、日历排除） | 蓝 `--q-info` |
| `warn` | 需要注意（暂停、阻塞、misfire、上次失败） | 橙 `#ef6c00` |
| `block` | 当前不会触发（错误、阻止项） | 红 `--q-negative` |
| `unknown` | 无法判断（未启用历史） | 灰 |

触发器状态用 `triggerStateMeta(state)`，执行状态用 `executionStatusMeta(status)`，
两者都返回 `{ level, label }`，避免各页面自己写 `switch`。

诊断检查的 `level` 与这里的级别是同一套枚举，直接传给 `levelIcon/levelClass` 即可。

## 4. 组件用法

- **列表**：`QList dense` + `QItem`，key 用等宽字体，名称与组拆两行。
  超过 50 行必须分页或分组，不允许一次性铺几千行。
- **批量操作**：勾选后底部出现粘性操作栏（`class="qb-selection"`），
  显示「已选 N」，操作走 `*/actions/bulk` 端点并逐项回显结果。
- **详情/确认**：`QDialog`（表单用 `QDrawer` 也行），危险操作要二次确认。
- **首屏**：`QSkeleton type="rect"`，不要用 spinner 占满整屏。
- **空状态**：一句话说明 + 下一步动作，不要只留空白。
- **错误**：`QBanner`（页面级）或 `QNotify`（操作级），文案直接显示后端 `detail`。

## 5. 刷新策略

| 场景 | 间隔 |
|---|---|
| 概览卡片、运行中计数 | 5 秒（`useResource` 的 `intervalMs`） |
| 执行历史的运行中条目 | 1 秒 |
| 列表页（任务/触发器/日历/历史） | 手动刷新 |
| 诊断 | 手动刷新（每次请求只读一次，不轮询） |

`useResource` 已经处理了两件事：标签页隐藏时停表、恢复可见时立刻读一次；
刷新失败保留旧数据并标记 `stale`（页头显示「数据已过期」），只有从未成功过才显示错误与重试。

## 6. 可访问性

- 图标按钮必须有 `aria-label`（例如头部主题按钮、刷新按钮）。
- 键盘焦点环统一由 `src/styles/quartzbox.scss` 提供，不要用 `outline: none` 去掉。
- 尊重 `prefers-reduced-motion`，全局已关闭过渡动画。
- 颜色不作为唯一信息载体：状态除颜色外还有图标或文字标签。

## 7. 文案

全部集中在 `src/i18n/zh-CN.ts`，按页面分组（`app` / `nav` / `overview` / `jobs` / `triggers` / `history` / `running` / `calendars` / `agenda` / `diagnostics` / `actions` / `createJob`）。
新增页面时在里面加一组，不要在模板里写中文字面量。
预留了 `Messages` 类型导出，加英文时并行写一份 `en-US.ts` 即可。
