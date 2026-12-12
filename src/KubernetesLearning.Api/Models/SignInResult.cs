using KubernetesLearning.Api.Persistence.Entities;

namespace KubernetesLearning.Api.Auth;

public sealed record SignInResult(User? User, string? Refusal)
{
    public static SignInResult Success(User user) => new(user, null);

    public static SignInResult Refused(string refusal) => new(null, refusal);
}
