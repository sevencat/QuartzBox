namespace QuartzBox;

using Microsoft.Extensions.Logging;

/// <summary>运行中任务的一条日志。</summary>
/// <param name="TimestampUtc">时间（UTC）。</param>
/// <param name="FireInstanceId">所属的 firing；无法关联时为 <see langword="null"/>。</param>
/// <param name="JobName">任务名称。</param>
/// <param name="JobGroup">任务分组。</param>
/// <param name="Level">日志级别。</param>
/// <param name="Category">日志分类（通常是 <c>ILogger</c> 的类别名）。</param>
/// <param name="Message">消息。</param>
public sealed record JobLogEntry(
    DateTimeOffset TimestampUtc,
    string? FireInstanceId,
    string? JobName,
    string? JobGroup,
    LogLevel Level,
    string? Category,
    string Message);

/// <summary>
/// 运行中任务日志的接收端。预留给后续的实时日志（SSE）功能，
/// 当前版本不注册实现，因此本接口不会被调用。
/// </summary>
/// <remarks>
/// 之所以提前定义：实时日志需要把 <see cref="ILoggerProvider"/> 里的日志按当前的 firing 归类，
/// 那部分要在采集侧预留归属信息，与存储契约解耦。
/// </remarks>
public interface IJobLogSink
{
    /// <summary>写入一条日志。实现必须快速返回，不能阻塞任务线程。</summary>
    /// <param name="entry">日志。</param>
    void Write(JobLogEntry entry);
}
