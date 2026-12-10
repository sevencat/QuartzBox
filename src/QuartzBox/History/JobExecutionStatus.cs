namespace QuartzBox;

/// <summary>一次任务执行的结果状态。</summary>
public enum JobExecutionStatus
{
    /// <summary>已开始、尚未结束。</summary>
    Running,

    /// <summary>正常执行完成。</summary>
    Succeeded,

    /// <summary>抛出异常而失败。</summary>
    Failed,

    /// <summary>执行过程中被取消。</summary>
    Cancelled,

    /// <summary>被触发器监听器否决，任务体未执行。</summary>
    Vetoed,

    /// <summary>触发器 misfire，本次计划未执行。</summary>
    Misfired,
}
