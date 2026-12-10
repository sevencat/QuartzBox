namespace QuartzBox;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>可创建任务类型目录的只读端点。</summary>
internal static class QuartzBoxJobTypeEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/job-types", (Delegate) ListAsync)
            .AddEndpointFilter(QuartzBoxAuthorizeFilter.Read)
            .WithName("QuartzBox.JobTypes");
    }

    private static IResult ListAsync(HttpContext http)
    {
        var catalog = http.RequestServices.GetRequiredService<QuartzBoxJobCatalog>();
        var descriptors = catalog.Descriptors;

        // 目录为空是正常状态（宿主没登记任何类型），前端据此隐藏「新建任务」入口。
        return Results.Json(
            new
            {
                items = descriptors,
                count = descriptors.Count,
                enabled = descriptors.Count > 0,
            },
            QuartzBoxApiConventions.JsonOptions);
    }
}
