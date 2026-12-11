namespace QuartzBox.Sample.Business;

/// <summary>
/// 一段与调度无关的业务逻辑：逐行导入数据。
/// </summary>
/// <remarks>
/// 注意这个类<b>没有</b>实现 <c>IJob</c>，<b>没有</b> <c>IJobExecutionContext</c> 参数，
/// 也不引用 Quartz。它可以在 Web 请求、控制台命令、单元测试里直接调用——
/// 任务只是它的一种触发方式。
/// </remarks>
public sealed class ImportHandler
{
    /// <summary>执行导入。</summary>
    /// <param name="rows">要导入的行数。</param>
    /// <param name="log">调用方提供的日志出口。</param>
    /// <param name="onProgress">每导入一行后回调一次（0-100）。可空。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task RunAsync(
        int rows,
        IImportLog log,
        Action<double, string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);

        log.Info($"开始导入，共 {rows} 行");

        for (var i = 1; i <= rows; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 真实项目这里是读一行、写一行；示例用一个短延迟模拟耗时。
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);

            if (i % 3 == 0)
            {
                log.Warn($"第 {i} 行缺少必填列，已跳过");
            }
            else
            {
                log.Info($"已导入第 {i} 行");
            }

            onProgress?.Invoke(i * 100.0 / rows, $"{i} / {rows}");
        }

        log.Info("导入完成");
    }

    /// <summary>演示失败路径：异常由调用方（任务体）记录，业务层不吞异常。</summary>
    /// <param name="log">日志出口。</param>
    /// <exception cref="InvalidOperationException">总是抛出，用于演示失败。</exception>
    public void FailFast(IImportLog log)
    {
        ArgumentNullException.ThrowIfNull(log);

        log.Info("准备执行一个注定失败的操作");
        throw new InvalidOperationException("示例：数据源连接被拒绝");
    }
}
