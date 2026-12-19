namespace KubernetesLearning.Api.Persistence.Entities;

public sealed class User
{
    public const int MaxDisplayNameLength = 40;

    public Guid Id { get; set; }

    public required string DisplayName { get; set; }

    public string? Email { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
