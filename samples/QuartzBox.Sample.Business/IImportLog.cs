namespace QuartzBox.Sample.Business;

/// <summary>
/// 业务层自己的日志入口。
/// </summary>
/// <remarks>
/// <para>
/// 这个接口故意只接收字符串：它不引用 <c>Microsoft.Extensions.Logging</c>，更不引用 Quartz 或 QuartzBox。
/// 业务代码只知道自己要「记一条日志」，不知道这条日志最终会进控制台、文件还是 Dashboard。
/// </para>
/// <para>
/// 宿主侧会写一个很薄的适配器把它接到日志实现上，见
/// <c>samples/QuartzBox.Sample/ImportLogAdapter.cs</c>。
/// </para>
/// </remarks>
public interface IImportLog
{
    /// <summary>记录一条普通信息。</summary>
    /// <param name="message">消息。</param>
    void Info(string message);

    /// <summary>记录一条警告。</summary>
    /// <param name="message">消息。</param>
    void Warn(string message);

    /// <summary>记录一条错误。</summary>
    /// <param name="message">消息。</param>
    /// <param name="exception">异常。</param>
    void Error(string message, Exception exception);
}
