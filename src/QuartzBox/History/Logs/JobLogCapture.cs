namespace QuartzBox;

using System.Text;

/// <summary>日志内容的裁剪规则。</summary>
internal static class JobLogCapture
{
    /// <summary>单条消息的最大长度；超出部分截断并标记。</summary>
    internal const int MaxMessageLength = 4 * 1024;

    /// <summary>截断过长的消息。</summary>
    /// <param name="message">原始消息。</param>
    internal static string Truncate(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        if (message.Length <= MaxMessageLength)
        {
            return message;
        }

        var builder = new StringBuilder(MaxMessageLength + 20);
        builder.Append(message, 0, MaxMessageLength);
        builder.Append("… (truncated)");
        return builder.ToString();
    }
}
