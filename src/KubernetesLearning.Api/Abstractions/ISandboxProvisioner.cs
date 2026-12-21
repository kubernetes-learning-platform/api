using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Provisioning;

public interface ISandboxProvisioner
{
    Task<Error?> StartAsync(Guid sessionId, CancellationToken cancellationToken);

    Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken);
}
