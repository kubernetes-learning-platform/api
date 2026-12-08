namespace KubernetesLearning.Api.Provisioning;

/// <summary>
/// Gets a sandbox for a session and gives it back. The real one goes through the RabbitMQ work queue to
/// envmgr (Milestone 2); <see cref="FakeProvisioner"/> needs no sandbox at all.
/// </summary>
public interface ISandboxProvisioner
{
    /// <summary>
    /// Asks for a sandbox for a session that was just created. It returns once the request is accepted;
    /// the session moves on to <c>starting</c> and <c>live</c> as the sandbox comes up.
    /// </summary>
    Task StartAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Gives back the sandbox of a session that has ended.</summary>
    Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken);
}
