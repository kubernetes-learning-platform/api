namespace KubernetesLearning.Api.Persistence.Entities;

public sealed class SessionEvent
{
    public Guid SessionId { get; set; }

    public long Seq { get; set; }

    public DateTimeOffset At { get; set; }

    public string Kind { get; set; } = "";

    public byte[] Payload { get; set; } = [];
}
