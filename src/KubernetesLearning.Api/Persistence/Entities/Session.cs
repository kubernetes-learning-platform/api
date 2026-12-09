namespace KubernetesLearning.Api.Persistence.Entities;

public sealed class Session
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public string? SandboxId { get; set; }

    public string? SandboxHost { get; set; }

    public string? ScenarioId { get; set; }

    public string? RepoUrl { get; set; }

    public SessionState Status { get; set; }

    public EndReason? EndReason { get; set; }

    public int TokensUsed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

public enum SessionState
{
    Queued,
    Starting,
    Live,
    Reconnecting,
    Ended,
    Failed,
}

public enum EndReason
{
    Learner,
    Idle,
    MaxLifetime,
    StartOver,
}
