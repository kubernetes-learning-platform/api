namespace KubernetesLearning.Api.Persistence.Entities;

public sealed class User
{
    public Guid Id { get; set; }

    public required string DisplayName { get; set; }

    public required string AuthProvider { get; set; }

    public required string AuthSubject { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
