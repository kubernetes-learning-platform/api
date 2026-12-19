using LoginRequest = KubernetesLearning.V1.LoginRequest;

namespace KubernetesLearning.Api.Auth;

public interface IAuthProvider
{
    Task<SignInResult> SignInAsync(LoginRequest request, CancellationToken cancellationToken);
}
