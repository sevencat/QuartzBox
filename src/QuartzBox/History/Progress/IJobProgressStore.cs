namespace QuartzBox;

/// <summary>
/// 一次执行的最新进度。只保存最新值，不保留历史。
/// </summary>
/// <param name="FireInstanceId">所属的 firing，等于执行记录的 <c>Id</c>。</param>
/// <param name="Percent">完成百分比，<c>0..100</c>。</param>
/// <param name="Message">可选的说明文字。</param>
/// <param name="UpdatedAtUtc">最后一次上报时间（UTC）。</param>
public sealed record JobProgressSnapshot(
    string FireInstanceId,
    double Percent,
    string? Message,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// 任务进度的存储契约。默认实现是进程内内存（<see cref="InMemoryJobProgressStore"/>）。
/// </summary>
/// <remarks>
/// <para>
/// 与执行历史、日志不同，本接口的方法<b>是同步的</b>：进度是「最新值覆盖」的实时状态，
/// 写一次只是改一个字典项。做成异步会诱导实现去写数据库，而进度可能每秒上报几十次，
/// 写库只会拖慢任务且没有价值——真正需要留存的信息应该写日志或执行结果。
/// </para>
/// <para>
/// 实现必须是线程安全的；调用方会吞掉异常，写失败不影响任务执行。
/// </para>
/// </remarks>
public interface IJobProgressStore
{
    /// <summary>写入或覆盖某个 firing 的进度。</summary>
    /// <param name="snapshot">快照。</param>
    void Write(JobProgressSnapshot snapshot);

    /// <summary>读取某个 firing 的最新进度；没有上报过时返回 <see langword="null"/>。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    JobProgressSnapshot? Read(string fireInstanceId);

    /// <summary>
    /// 批量读取多个 firing 的进度。「运行中」列表用它避免逐个查询。
    /// </summary>
    /// <param name="fireInstanceIds">执行的 FireInstanceId 集合。</param>
    /// <returns>只包含有进度上报的 firing；键是 FireInstanceId。</returns>
    IReadOnlyDictionary<string, JobProgressSnapshot> ReadMany(IEnumerable<string> fireInstanceIds);

    /// <summary>删除某个 firing 的进度。任务执行结束时由内部调用。</summary>
    /// <param name="fireInstanceId">执行的 FireInstanceId。</param>
    void Remove(string fireInstanceId);
}
