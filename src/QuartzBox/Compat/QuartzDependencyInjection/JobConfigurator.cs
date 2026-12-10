#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
namespace Quartz;

/// <summary>
/// <see cref="JobBuilder"/> 的子类，额外记录用户是否显式给过 identity。
/// </summary>
/// <remarks>
/// 原实现读 <c>JobBuilder.Key</c>（internal）判断；这里通过重写接口方法来记录，
/// 只依赖公开 API。调用方经 <see cref="IJobConfigurator"/> 使用，因此接口派发会命中这些方法。
/// </remarks>
internal sealed class JobConfigurator : JobBuilder, IJobConfigurator
{
    private JobKey? identity;

    /// <summary>用户是否通过 <c>WithIdentity</c> 显式指定过 key。</summary>
    internal bool HasCustomIdentity => identity is not null;

    public new IJobConfigurator WithIdentity(string name)
    {
        identity = new JobKey(name);
        base.WithIdentity(name);
        return this;
    }

    public new IJobConfigurator WithIdentity(string name, string @group)
    {
        identity = new JobKey(name, @group);
        base.WithIdentity(name, @group);
        return this;
    }

    public new IJobConfigurator WithIdentity(JobKey jobKey)
    {
        identity = jobKey;
        base.WithIdentity(jobKey);
        return this;
    }
}
