#nullable enable
#pragma warning disable CS8600, CS8601, CS8602, CS8603, CS8604, CS8618, CS8619, CS8625
using System;
using System.Runtime.Serialization;

namespace Quartz;

[Serializable]
public sealed class JsonSerializationException : SchedulerException
{
    public JsonSerializationException(string message) : base(message)
    {
    }

    public JsonSerializationException(string message, Exception? innerException) : base(message, innerException)
    {
    }

    private JsonSerializationException(SerializationInfo info, StreamingContext context) : base(info, context)
    {
    }
}
