using KubernetesLearning.Api.Persistence.Entities;
using LoginRequest = KubernetesLearning.V1.LoginRequest;

namespace KubernetesLearning.Api.Auth;

public interface IAuthProvider
{
    string Name { get; }

    Task<SignInResult> SignInAsync(LoginRequest request, CancellationToken cancellationToken);
}

public sealed record SignInResult(User? User, string? Refusal)
{
    public static SignInResult Success(User user) => new(user, null);

    public static SignInResult Refused(string refusal) => new(null, refusal);
}
