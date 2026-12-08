namespace KubernetesLearning.Api.Persistence.Entities;

/// <summary>
/// An account. <see cref="AuthProvider"/> and <see cref="AuthSubject"/> together identify it, so a later
/// sign-in mechanism adds its own accounts without colliding with existing ones.
/// </summary>
public sealed class User
{
    public Guid Id { get; set; }

    /// <summary>The name shown in the UI, spelled as at the first sign-in.</summary>
    public required string DisplayName { get; set; }

    /// <summary>The <c>IAuthProvider</c> that made the account, such as <c>name</c>.</summary>
    public required string AuthProvider { get; set; }

    /// <summary>That provider's stable ID for the user.</summary>
    public required string AuthSubject { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
