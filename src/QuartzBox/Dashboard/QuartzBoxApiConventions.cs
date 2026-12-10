namespace QuartzBox;

using System.Text.Json;

using Microsoft.AspNetCore.Http;

/// <summary>Dashboard API 的 JSON 与错误响应约定。</summary>
internal static class QuartzBoxApiConventions
{
    /// <summary>
    /// 写操作必须携带的请求头。用于挡掉跨站表单提交（cookie 认证下的 CSRF）。
    /// </summary>
    internal const string RequestHeader = "X-QuartzBox-Request";

    /// <summary>
    /// API 的 JSON 序列化配置。与执行历史共用同一份：
    /// 落库的形状与接口返回的形状必须一致，否则外部存储实现容易各写一套。
    /// </summary>
    internal static JsonSerializerOptions JsonOptions => JobExecutionJson.Options;

    /// <summary>404：目标 key 不存在。</summary>
    internal static IResult NotFound(string what, string key) =>
        Results.Problem(
            title: "Not found",
            detail: $"{what} '{key}' does not exist.",
            statusCode: StatusCodes.Status404NotFound);

    /// <summary>409：状态冲突（重复创建、非法状态迁移等）。</summary>
    internal static IResult Conflict(string detail) =>
        Results.Problem(title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict);

    /// <summary>400：请求参数非法。</summary>
    internal static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid request", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>401：未通过授权。</summary>
    internal static IResult Unauthorized(string detail) =>
        Results.Problem(title: "Unauthorized", detail: detail, statusCode: StatusCodes.Status401Unauthorized);

    /// <summary>403：已授权但无权执行该操作（只读模式或缺少 CSRF 头）。</summary>
    internal static IResult Forbidden(string detail) =>
        Results.Problem(title: "Forbidden", detail: detail, statusCode: StatusCodes.Status403Forbidden);
}
