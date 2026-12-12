namespace KubernetesLearning.Api.Provisioning;

public interface ISandboxProvisioner
{
    Task StartAsync(Guid sessionId, CancellationToken cancellationToken);

    Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken);
}
