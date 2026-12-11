namespace QuartzBox;

using Microsoft.Extensions.Logging;

/// <summary>
/// 把任务体里的 <c>ILogger</c> 输出旁路一份到 Dashboard 的日志里。
/// </summary>
/// <remarks>
/// <para>
/// 有了它，现有任务代码不用改就能在界面上看到日志——只要那段代码在任务执行期间运行
/// （<see cref="JobLogScope"/> 里有当前 firing）。
/// </para>
/// <para>
/// 默认只做实时广播、不落库（<see cref="QuartzBoxOptions.LogPersistence"/> 为
/// <see cref="JobLogPersistence.None"/>）：一个任务一次执行可能打几十行，
/// 全量落库会把历史表撑大且多是框架噪音。
/// </para>
/// <para>
/// <b>依赖限制</b>：本类和 <see cref="JobLogRecorder"/> 都不能注入 <c>ILogger</c>——
/// 它们本身就是 <c>ILoggerFactory</c> 的构造输入，注入会形成循环依赖。
/// </para>
/// </remarks>
internal sealed class JobLoggingProvider : ILoggerProvider
{
    private readonly JobLogRecorder recorder;
    private readonly bool storeByDefault;

    public JobLoggingProvider(JobLogRecorder recorder, QuartzBoxOptions options)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        ArgumentNullException.ThrowIfNull(options);

        this.recorder = recorder;
        storeByDefault = options.LogPersistence == JobLogPersistence.All;
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        new JobLoggingBridge(recorder, categoryName, storeByDefault);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <summary>真正做转发的 logger：只在任务执行期间生效。</summary>
    private sealed class JobLoggingBridge : ILogger
    {
        private readonly JobLogRecorder recorder;
        private readonly string category;
        private readonly bool storeByDefault;

        public JobLoggingBridge(JobLogRecorder recorder, string category, bool storeByDefault)
        {
            this.recorder = recorder;
            this.category = category;
            this.storeByDefault = storeByDefault;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <remarks>
        /// 这里<b>不</b>按类别名前缀过滤：曾经想跳过本库自身的日志以规避递归，
        /// 但那会误伤命名空间恰好以 <c>QuartzBox</c> 开头的业务代码。
        /// 现在日志链路（<see cref="JobLogRecorder"/> / <see cref="JobLogWriter"/>）不依赖
        /// <c>ILogger</c>，本身就不会递归，不必过滤。
        /// </remarks>
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            // 不在任务执行期间：没有 firing 可归属，交回宿主自己的日志处理。
            var scope = JobLogScope.Current;
            if (scope is null)
            {
                return;
            }

            string message;

            try
            {
                message = formatter(state, exception);
            }
            catch (Exception)
            {
                // 自定义 formatter 出错不能让任务挂掉。
                message = state?.ToString() ?? string.Empty;
            }

            if (string.IsNullOrEmpty(message) && exception is null)
            {
                return;
            }

            if (exception is not null)
            {
                // 异常堆栈是排查的关键，一并带上（后续会被统一截断）。
                message = string.IsNullOrEmpty(message)
                    ? exception.ToString()
                    : $"{message}{Environment.NewLine}{exception}";
            }

            var entry = new JobLogEntry(
                DateTimeOffset.UtcNow,
                scope.FireInstanceId,
                scope.JobName,
                scope.JobGroup,
                logLevel,
                category,
                JobLogCapture.Truncate(message));

            recorder.Record(entry, JobLogPersist.Default, storeByDefault);
        }
    }
}
