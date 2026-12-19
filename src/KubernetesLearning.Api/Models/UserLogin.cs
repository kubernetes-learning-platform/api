namespace KubernetesLearning.Api.Persistence.Entities;

public sealed class UserLogin
{
    public required string Provider { get; set; }

    public required string Subject { get; set; }

    public Guid UserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
