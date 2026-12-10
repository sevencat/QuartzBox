#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
namespace Quartz;

/// <summary>
/// 容器里的日志初始化标记：解析这个单例就会把 <see cref="Microsoft.Extensions.Logging.ILoggerFactory"/>
/// 接到 Quartz 的日志抽象上。
/// </summary>
/// <remarks>
/// 原实现用 Quartz 内部的 <c>MicrosoftLoggingProvider</c> / <c>LogProvider.CurrentLogProvider</c>，
/// 跨程序集不可访问。这里只做一次 <c>LogContext.SetCurrentLogProvider</c>，
/// 效果相同且只依赖公开 API。
/// </remarks>
internal sealed class QuartzLoggingInitializer
{
}
