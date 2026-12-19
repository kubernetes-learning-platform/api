using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Auth;

public sealed record SignInMethods(IReadOnlyList<AuthMethod> Offered)
{
    public bool Offers(AuthMethod method) => Offered.Contains(method);
}
