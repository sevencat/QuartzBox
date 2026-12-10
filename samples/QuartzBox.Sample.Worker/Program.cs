using Quartz;
using QuartzBox;
using QuartzBox.Sample.Worker;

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

// 纯后台服务：不挂 Dashboard，只接入执行历史等服务。
builder.Services.AddQuartzBox();

var host = builder.Build();
await host.RunAsync();
