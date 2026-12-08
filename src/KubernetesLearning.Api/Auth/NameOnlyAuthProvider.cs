using KubernetesLearning.Api.Persistence;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Auth;

/// <summary>
/// Milestone 1 sign-in: the display name is the account. Names are trimmed and compared without case,
/// so "Alice", "alice " and "ALICE" sign in to one account, which keeps the spelling of its first sign-in.
/// </summary>
public sealed class NameOnlyAuthProvider(AppDbContext db, TimeProvider time) : IAuthProvider
{
    public const int MaxNameLength = 40;

    public string Name => "name";

    public async Task<SignInResult> SignInAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        var displayName = request.DisplayName.Trim();
        if (displayName.Length == 0)
        {
            return SignInResult.Refused("Enter a name.");
        }

        if (displayName.Length > MaxNameLength)
        {
            return SignInResult.Refused($"Use a name of at most {MaxNameLength} characters.");
        }

        if (displayName.Any(char.IsControl))
        {
            return SignInResult.Refused("The name contains characters that aren't allowed.");
        }

        var subject = displayName.ToUpperInvariant();

        // One upsert, so two tabs signing in at once get the same account.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO users (id, display_name, auth_provider, auth_subject, created_at)
            VALUES ({Guid.CreateVersion7()}, {displayName}, {Name}, {subject}, {time.GetUtcNow()})
            ON CONFLICT (auth_provider, auth_subject) DO NOTHING
            """,
            cancellationToken);

        var user = await db.Users.AsNoTracking()
            .SingleAsync(u => u.AuthProvider == Name && u.AuthSubject == subject, cancellationToken);

        return SignInResult.Success(user);
    }
}
