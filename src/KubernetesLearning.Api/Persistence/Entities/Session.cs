namespace KubernetesLearning.Api.Persistence.Entities;

/// <summary>
/// A learner's lab session. A user has at most one active session, enforced by a partial unique index.
/// </summary>
public sealed class Session
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The sandbox that runs the cluster. Not set until a sandbox is assigned.</summary>
    public string? SandboxId { get; set; }

    /// <summary>The envmgr address of that sandbox. Not set until a sandbox is assigned.</summary>
    public string? SandboxHost { get; set; }

    /// <summary>The scenario. Not set for a blank cluster.</summary>
    public string? ScenarioId { get; set; }

    /// <summary>A repository to deploy into the cluster (stretch goal). Not set for now.</summary>
    public string? RepoUrl { get; set; }

    public SessionState Status { get; set; }

    /// <summary>Why the session ended. Set once it is <see cref="SessionState.Ended"/>.</summary>
    public EndReason? EndReason { get; set; }

    /// <summary>LLM tokens the helper has used, counted against the per-session budget.</summary>
    public int TokensUsed { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the session went live.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

/// <summary>A session's stage, stored as lowercase text (<c>queued</c>, <c>starting</c>, …).</summary>
public enum SessionState
{
    Queued,
    Starting,
    Live,
    Reconnecting,
    Ended,
    Failed,
}

/// <summary>Why a session ended, stored as lowercase text.</summary>
public enum EndReason
{
    Learner,
    Idle,
    MaxLifetime,
    StartOver,
}
