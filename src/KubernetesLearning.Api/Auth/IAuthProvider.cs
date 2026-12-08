using KubernetesLearning.Api.Persistence.Entities;
using LoginRequest = KubernetesLearning.V1.LoginRequest;

namespace KubernetesLearning.Api.Auth;

/// <summary>
/// Turns a sign-in request into an account. The mechanism can change; this abstraction stays.
/// </summary>
public interface IAuthProvider
{
    /// <summary>The value stored in <c>users.auth_provider</c> for accounts this provider makes.</summary>
    string Name { get; }

    /// <summary>Finds or creates the account for a sign-in request, or says why the request is refused.</summary>
    Task<SignInResult> SignInAsync(LoginRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The outcome of <see cref="IAuthProvider.SignInAsync"/>: the account, or a refusal safe to show in the UI.
/// </summary>
public sealed record SignInResult(User? User, string? Refusal)
{
    public static SignInResult Success(User user) => new(user, null);

    public static SignInResult Refused(string refusal) => new(null, refusal);
}
