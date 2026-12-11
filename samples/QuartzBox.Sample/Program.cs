using Quartz;
using QuartzBox;
using QuartzBox.Sample;
using QuartzBox.Sample.Business;

var builder = WebApplication.CreateBuilder(args);

// 宿主自己的 Quartz 配置保持不变：QuartzBox 只做补充。
builder.Services.AddQuartz(q =>
{
    // 默认 4 步，配合 DemoJob 里的停顿，能在「运行中」页面看清进度条。
    q.AddJob<DemoJob>(job => job
        .WithIdentity("demo", "sample")
        .UsingJobData("message", "DemoJob fired")
        .UsingJobData("repeat", 4));

    q.AddTrigger(trigger => trigger
        .ForJob("demo", "sample")
        .WithIdentity("demo-every-10s", "sample")
        .WithSimpleSchedule(schedule => schedule.WithIntervalInSeconds(10).RepeatForever()));
});

builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

// 业务层：ImportHandler 只看得到自己的 IImportLog，不引用 Quartz / QuartzBox。
builder.Services.AddSingleton<ImportHandler>();

// 宿主侧唯一的胶水：把业务接口接到 QuartzBox 的日志上。
// 因为 IJobLogger 的无 context 重载按当前 firing 自动归属，这个适配器可以是单例。
builder.Services.AddSingleton<IImportLog, JobLogImportLogAdapter>();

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
