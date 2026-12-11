using Quartz;
using QuartzBox;
using QuartzBox.Sample.Worker;
using QuartzBox.Sample.SqliteStore;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddQuartz(q =>
{
    q.AddJob<HeartbeatJob>(job => job.WithIdentity("heartbeat", "worker"));
    q.AddTrigger(trigger => trigger
        .ForJob("heartbeat", "worker")
        .WithIdentity("heartbeat-every-minute", "worker")
        .WithSimpleSchedule(schedule => schedule.WithIntervalInMinutes(1).RepeatForever()));
});

builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

// 纯后台服务：不挂 Dashboard。
// 执行历史换成 SQLite：只要在 AddQuartzBox 之前注册自己的实现即可
// （AddQuartzBox 内部用 TryAdd，不会覆盖宿主已注册的存储）。
var databasePath = Path.Combine(AppContext.BaseDirectory, "quartzbox-history.db");
builder.Services.AddSingleton<IJobExecutionStore>(
    new SqliteJobExecutionStore($"Data Source={databasePath}"));

builder.Services.AddQuartzBox(options =>
{
    // 存量数据由 SQLite 自己管理生命周期，这里关掉内存存储的按时间裁剪。
    options.HistoryRetention = null;
});

var host = builder.Build();
await host.RunAsync();
