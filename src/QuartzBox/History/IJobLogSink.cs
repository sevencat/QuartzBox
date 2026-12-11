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
/// 实时日志的接收端：每条日志在<b>入库之前</b>先交给它一次，用于推送给正在看的浏览器。
/// </summary>
/// <remarks>
/// <para>
/// 默认实现是内部的 <c>JobLogStreamHub</c>，由 <c>GET /api/executions/{id}/stream</c>（SSE）消费。
/// 宿主可以注册自己的实现覆盖它——例如转发到已有的消息总线或日志聚合服务。
/// </para>
/// <para>
/// <b>实现必须快速返回</b>：调用方是任务线程，慢实现会直接拖慢任务。
/// 需要异步动作时自己入队，不要在这里 await。
/// </para>
/// <para>
/// 没有注册实现时（例如宿主显式移除）采集侧会跳过这一步，日志照常入库。
/// </para>
/// </remarks>
public interface IJobLogSink
{
    /// <summary>写入一条日志。实现必须快速返回，不能阻塞任务线程。</summary>
    /// <param name="entry">日志。</param>
    void Write(JobLogEntry entry);
}
