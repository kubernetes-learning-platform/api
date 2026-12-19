using KubernetesLearning.V1;
using User = KubernetesLearning.Api.Persistence.Entities.User;

namespace KubernetesLearning.Api.Auth;

public sealed class NameOnlyAuthProvider(Accounts accounts) : IAuthProvider
{
    private const string Provider = "name";

    public async Task<SignInResult> SignInAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var displayName = request.DisplayName.Trim();
        if (displayName.Length == 0)
        {
            return SignInResult.Refused("Enter a name.");
        }

        if (displayName.Length > User.MaxDisplayNameLength)
        {
            return SignInResult.Refused($"Use a name of at most {User.MaxDisplayNameLength} characters.");
        }

        if (displayName.Any(char.IsControl))
        {
            return SignInResult.Refused("The name contains characters that aren't allowed.");
        }

        return SignInResult.Success(await accounts.FindOrCreateAsync(
            Provider, displayName.ToUpperInvariant(), displayName, emails: [], cancellationToken));
    }
}
