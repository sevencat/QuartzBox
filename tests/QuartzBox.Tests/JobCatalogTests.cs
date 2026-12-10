using System.Text.Json;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Quartz;

using Xunit;

namespace QuartzBox.Tests;

public sealed class JobCatalogTests
{
    // 未标注特性：即使显式登记也不该有默认说明；用显式 Register 验证「能登记」。
    private sealed class PlainJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    [QuartzBoxJob(Name = "生成日报", Group = "reports", Description = "每天汇总前一日数据")]
    [QuartzBoxJobParameter("region", QuartzBoxParameterType.String, Required = true, Description = "数据区域")]
    [QuartzBoxJobParameter("days", QuartzBoxParameterType.Int, DefaultValue = "1")]
    [QuartzBoxJobParameter("apiToken", QuartzBoxParameterType.String, Required = true, Secret = true)]
    [QuartzBoxJobParameter("dryRun", QuartzBoxParameterType.Bool)]
    [QuartzBoxJobParameter("since", QuartzBoxParameterType.DateTime)]
    private sealed class ReportJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    /// <summary>没有特性的任务不会被子任务里的程序集扫描收进来。</summary>
    private sealed class AnonymousJob : IJob
    {
        public Task Execute(IJobExecutionContext context) => Task.CompletedTask;
    }

    private sealed class FakeAsset : IWebUiAsset
    {
        public bool Exists => true;

        public ReadOnlyMemory<byte> Gzip => new([1]);

        public ReadOnlyMemory<byte> Plain => "<p/>"u8.ToArray();

        public string Version => "test";
    }

    [Fact]
    public void Register_RejectsNonJobType()
    {
        var catalog = new QuartzBoxJobCatalog();

        Assert.Throws<ArgumentException>(() => catalog.Register(typeof(string)));
    }

    [Fact]
    public void Register_ReadsAttributeMetadataAndParameters()
    {
        var catalog = new QuartzBoxJobCatalog().Register<ReportJob>();

        var descriptor = Assert.Single(catalog.Descriptors);

        Assert.Equal("生成日报", descriptor.Name);
        Assert.Equal("reports", descriptor.Group);
        Assert.Equal("每天汇总前一日数据", descriptor.Description);
        Assert.Equal(typeof(ReportJob).FullName, descriptor.JobType);

        Assert.Equal(5, descriptor.Parameters.Count);

        var region = descriptor.Parameters.Single(item => item.Key == "region");
        Assert.Equal(QuartzBoxParameterType.String, region.Type);
        Assert.True(region.Required);
        Assert.False(region.Secret);

        var token = descriptor.Parameters.Single(item => item.Key == "apiToken");
        Assert.True(token.Secret);

        var days = descriptor.Parameters.Single(item => item.Key == "days");
        Assert.Equal("1", days.DefaultValue);
        Assert.Equal("int", days.TypeName);
    }

    [Fact]
    public void Register_WithoutAttribute_UsesTypeNameAndDefaultGroup()
    {
        var catalog = new QuartzBoxJobCatalog().Register<PlainJob>();

        var descriptor = Assert.Single(catalog.Descriptors);

        Assert.Equal(nameof(PlainJob), descriptor.Name);
        Assert.Equal(SchedulerConstants.DefaultGroup, descriptor.Group);
        Assert.Null(descriptor.Description);
        Assert.Empty(descriptor.Parameters);
    }

    [Fact]
    public void ScanAssembly_OnlyPicksAttributedTypes()
    {
        var catalog = new QuartzBoxJobCatalog();
        var count = catalog.ScanAssemblyContaining<ReportJob>();

        Assert.True(count >= 1);

        var names = catalog.Descriptors.Select(item => item.Name).ToArray();
        Assert.Contains("生成日报", names);

        // 没标特性的任务不进来：扫描不是「把程序集里所有 IJob 都暴露出去」。
        Assert.DoesNotContain(catalog.Descriptors, item => item.JobType == typeof(AnonymousJob).FullName);
    }

    [Fact]
    public void TryResolveType_OnlyReturnsRegisteredTypes()
    {
        var catalog = new QuartzBoxJobCatalog().Register<ReportJob>();
        var fullName = typeof(ReportJob).FullName!;

        Assert.True(catalog.TryResolveType(fullName, out var resolved));
        Assert.Equal(typeof(ReportJob), resolved);

        Assert.False(catalog.TryResolveType(typeof(AnonymousJob).FullName, out _));
        Assert.False(catalog.TryResolveType(null, out _));
        Assert.False(catalog.TryResolveType(string.Empty, out _));
    }

    [Theory]
    [InlineData(QuartzBoxParameterType.Int, "42", 42)]
    [InlineData(QuartzBoxParameterType.Long, "9007199254740993", 9007199254740993L)]
    [InlineData(QuartzBoxParameterType.Double, "1.5", 1.5)]
    [InlineData(QuartzBoxParameterType.Bool, "true", true)]
    [InlineData(QuartzBoxParameterType.String, " hello ", "hello")]
    public void TryConvert_ProducesTypedValues(QuartzBoxParameterType type, string input, object expected)
    {
        var parameter = new QuartzBoxJobParameterDescriptor("x", type, Required: false, Secret: false, null, null);

        Assert.True(QuartzBoxJobCatalog.TryConvert(parameter, input, out var converted, out var error), error);
        Assert.Equal(expected, converted);
    }

    [Fact]
    public void TryConvert_DateTime_IsUtc()
    {
        var parameter = new QuartzBoxJobParameterDescriptor(
            "since",
            QuartzBoxParameterType.DateTime,
            false,
            false,
            null,
            null);

        Assert.True(QuartzBoxJobCatalog.TryConvert(parameter, "2026-03-01T10:00:00+08:00", out var converted, out var error), error);

        var value = Assert.IsType<DateTimeOffset>(converted);
        Assert.Equal(TimeSpan.Zero, value.Offset);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 2, 0, 0, TimeSpan.Zero), value);
    }

    [Fact]
    public void TryConvert_RejectsInvalidValues()
    {
        var parameter = new QuartzBoxJobParameterDescriptor(
            "count",
            QuartzBoxParameterType.Int,
            false,
            false,
            null,
            null);

        Assert.False(QuartzBoxJobCatalog.TryConvert(parameter, "abc", out _, out var error));
        Assert.Contains("count", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryConvert_EnforcesRequired()
    {
        var parameter = new QuartzBoxJobParameterDescriptor(
            "region",
            QuartzBoxParameterType.String,
            Required: true,
            Secret: false,
            null,
            null);

        Assert.False(QuartzBoxJobCatalog.TryConvert(parameter, null, out _, out var error));
        Assert.Contains("required", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryConvert_AllowsOptionalEmpty()
    {
        var parameter = new QuartzBoxJobParameterDescriptor(
            "note",
            QuartzBoxParameterType.String,
            Required: false,
            Secret: false,
            null,
            null);

        Assert.True(QuartzBoxJobCatalog.TryConvert(parameter, null, out var converted, out _));
        Assert.Null(converted);
    }

    [Fact]
    public async Task JobTypesEndpoint_ReturnsEmptyCatalogGracefully()
    {
        await using var server = await ApiServer.StartAsync(configureCatalog: false);

        using var response = await server.Client.GetAsync("/quartz/api/job-types");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, body);

        using var json = JsonDocument.Parse(body);
        Assert.False(json.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, json.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task JobTypesEndpoint_ListsRegisteredTypes()
    {
        await using var server = await ApiServer.StartAsync(configureCatalog: true);

        using var response = await server.Client.GetAsync("/quartz/api/job-types");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var root = json.RootElement;
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, root.GetProperty("count").GetInt32());

        var item = root.GetProperty("items")[0];
        Assert.Equal("生成日报", item.GetProperty("name").GetString());
        Assert.Equal("reports", item.GetProperty("group").GetString());
        Assert.Equal(5, item.GetProperty("parameters").GetArrayLength());

        var keys = item.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("key").GetString())
            .ToArray();

        Assert.Contains("apiToken", keys);
        Assert.Contains("region", keys);
    }

    private sealed class ApiServer : IAsyncDisposable
    {
        private readonly WebApplication app;

        private ApiServer(WebApplication app, HttpClient client)
        {
            this.app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<ApiServer> StartAsync(bool configureCatalog)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(NullLoggerProvider.Instance);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddQuartzBox(options =>
            {
                options.RegisterHostedService = false;
                options.ConfigureQuartz = quartz =>
                    quartz.SetProperty("quartz.scheduler.instanceName", "qb-catalog-" + Guid.NewGuid().ToString("N"));

                if (configureCatalog)
                {
                    options.JobCatalog.Register<ReportJob>();
                }
            });

            builder.Services.AddSingleton<IWebUiAsset, FakeAsset>();

            var app = builder.Build();
            app.MapQuartzBox();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new ApiServer(app, new HttpClient { BaseAddress = new Uri(address) });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
