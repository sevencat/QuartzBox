using Quartz;
using QuartzBox;
using QuartzBox.Sample;

var builder = WebApplication.CreateBuilder(args);

// 宿主自己的 Quartz 配置保持不变：QuartzBox 只做补充。
builder.Services.AddQuartz(q =>
{
    q.AddJob<DemoJob>(job => job.WithIdentity("demo", "sample"));
    q.AddTrigger(trigger => trigger
        .ForJob("demo", "sample")
        .WithIdentity("demo-every-10s", "sample")
        .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(10).RepeatForever()));
});

builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

builder.Services.AddQuartzBox(options =>
{
    options.Title = "QuartzBox Sample";

    // 登记可以创建的任务类型；扫描只针对显式给定的程序集。
    options.JobCatalog.ScanAssemblyContaining<DemoJob>();
});

var app = builder.Build();

// Minimal API 路由组：不带 app.Use(...) 中间件。
app.MapQuartzBox();

app.MapGet("/", () => Results.Redirect(app.Services.GetRequiredService<QuartzBoxOptions>().PathBase + "/"));

app.Run();
