# 第三方代码声明

## Quartz.NET（Apache License 2.0）

本项目把下列 Quartz.NET 组件的源码内置进 `src/QuartzBox/Compat/`，使宿主只依赖 `Quartz` 一个包，
不必再安装任何 `Quartz.*` 附加包（DI、Hosting、序列化全部内置）。

| 来源 | 版本 | 位置 |
|---|---|---|
| `quartznet/quartznet` 仓库 `src/Quartz.Extensions.DependencyInjection` | v3.22.9 | `src/QuartzBox/Compat/QuartzDependencyInjection/` |
| `quartznet/quartznet` 仓库 `src/Quartz.Extensions.Hosting` | v3.22.9 | `src/QuartzBox/Compat/QuartzHosting/` |
| `quartznet/quartznet` 仓库 `src/Quartz.Serialization.SystemTextJson` | v3.22.9 | `src/QuartzBox/Compat/QuartzSystemTextJson/` |

许可证全文见 `src/QuartzBox/Compat/Quartz-LICENSE.txt`（Apache License 2.0）。
版权归 Quartz.NET 原作者所有，文件内保留原始许可头。

序列化只使用 .NET 自带的 `System.Text.Json`（net8.0 无需额外包），不引入 `Newtonsoft.Json`。

### 为什么需要改源码

Quartz 是强名称程序集，只对名称为 `Quartz.Extensions.DependencyInjection` 且带其公钥的程序集开放
`internal`（见 Quartz 的 `AssemblyInfoExtras.cs`）。DI 包实际使用了若干 Quartz 内部成员，
换成别的程序集名后在 JIT 阶段会抛 `TypeAccessException` / `MethodAccessException`。
因此这里保留源码并把内部访问替换为公开 API，而不是 ILRepack 或另起程序集名。

### QuartzDependencyInjection

- `ServiceCollectionQuartzConfigurator` 不再实现内部接口 `IContainerConfigurationSupport`，
  删除对应的 `RegisterSingleton`；插件仍按 `quartz.plugin.<name>.type` 正常加载，只是不再额外注册为 DI 单例。
- 日志接线：原实现用内部 `MicrosoftLoggingProvider` / `LogProvider.CurrentLogProvider`，
  改为 `LogContext.SetCurrentLogProvider(ILoggerFactory)` + 标记单例 `QuartzLoggingInitializer`。
- `ContainerConfigurationProcessor` 改用容器里的 `ILogger<ContainerConfigurationProcessor>`，
  不再是静态 `LogProvider.GetLogger`；其构造前会先完成日志接线，避免进程内二次建容器时
  静态 provider 指向已释放的 `ILoggerFactory`。
- `TriggerConfigurator` / `JobConfigurator` 自己记录 identity（原实现读 internal 的 `Key`）；
  `TriggerBuilder` 改用公开的 `TriggerBuilder.Create()`（无参构造是 internal）。
- `ScheduleJob<T>` 不再修改 `JobDetailImpl.Key`（setter 是 internal），改为先确定触发器 key，
  再在 `Build()` 之前给任务设置同一个 key，产生的任务/触发器 key 组合与原来一致。
- `QuartzOptions.AddJob/AddTrigger` 判断“是否自动生成 identity”时，改为识别
  “默认分组 + Guid” 形式的 key（原实现读 internal 的 `Builder.Key`）。
- `JsonSchedulingHelper` 的 misfire 整数改为映射到公开的具名重载
  （`WithMisfireHandlingInstructionIgnoreMisfires/FireNow/...`），`SmartPolicy`(0) 视作默认不处理。
- `UseExecutionLimits` 里 `ExecutionLimits.DefaultGroupKey`（internal 常量，值为空串）改用 `长度 == 0` 判断。
- `ExceptionHelper.ThrowArgumentException` 改为直接 `throw new ArgumentException`。
- 移除全部条件编译：原源码为 `net462`/`net472`/`netstandard2.0`/`net6+` 多目标，
  本项目只面向 `net8.0`。`#if NET8_0_OR_GREATER` / `NET6_0_OR_GREATER` / `NETCOREAPP3_1_OR_GREATER`
  的分支内容直接展开，`#if !NET8_0_OR_GREATER` 的回退分支（反射探测 `ServiceDescriptor.IsKeyedService`）
  整段删除，改用 net8 的 `IsKeyedService` 属性。
- 所有文件加 `#nullable enable` 与 `#pragma warning disable CS8600/CS8601/CS8602/CS8603/CS8604/CS8618/CS8619/CS8625`，
  以在 `TreatWarningsAsErrors` 下保持原始可空性语义。
- 未包含 `AssemblyInfoExtras.cs`（仅供原仓库测试程序集开放 internal）。

### QuartzHosting

- `QuartzHostedService.StartAsync` 原调用内部 `TimerLimits.EnsureWaitable`，改为等价的负数校验。
- 未包含 `NamedSchedulerHostedService`（依赖 DI 包的内部类型）。托管启动只覆盖默认调度器；
  `AddQuartz("name", ...)` 注册的命名调度器需要宿主自行启动。
- 移除 `Lifetime` 别名与 `#if NETCOREAPP3_1_OR_GREATER`，直接使用 `IHostApplicationLifetime`。
- 未包含 `AssemblyInfoExtras.cs`。

### QuartzSystemTextJson

- `Converters/TriggerConverter.cs` 去掉内部接口 `Quartz.Spi.INextVersionTrigger` 的
  `ExecutionGroup` / `PreferredNode` / `PreferredNodeAuto` 读写（集群节点分配特性，本项目不使用）。
- 移除全部条件编译，只保留 `net8.0` 的分支。
- 所有文件加 `#nullable enable` 与同一组 `#pragma`。
- 未包含 `AssemblyInfoExtras.cs`。

### 与官方包共存

内置源码保留原命名空间（`Quartz`、`Quartz.Simpl`、`Quartz.Converters` 等）。若同一项目同时引用
`Quartz.Extensions.DependencyInjection`、`Quartz.Extensions.Hosting`、`Quartz.AspNetCore`
或任一 `Quartz.Serialization.*` 包，会出现同名类型冲突（CS0433）。使用本包时请不要再引用这些包。

数据库持久化时用 `store.UseSystemTextJsonSerializer()`（内置实现），无需其他 JSON 库。
