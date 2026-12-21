namespace KubernetesLearning.Api.Sessions;

public sealed class SandboxLostEventArgs(Guid sessionId, string failure) : EventArgs
{
    public Guid SessionId { get; } = sessionId;

    public string Failure { get; } = failure;
}
