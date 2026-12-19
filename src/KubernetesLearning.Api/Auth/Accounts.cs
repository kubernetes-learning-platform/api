using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Auth;

public sealed class Accounts(AppDbContext db, TimeProvider time)
{
    private const long SignInLock = 0x6B7562656C6162;

    public async Task<User> FindOrCreateAsync(
        string provider,
        string subject,
        string displayName,
        IReadOnlyList<string> emails,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(emails);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({SignInLock})", cancellationToken);

        var login = await db.UserLogins.SingleOrDefaultAsync(l => l.Provider == provider && l.Subject == subject, cancellationToken);
        var user = login is null ? null : await db.Users.SingleAsync(u => u.Id == login.UserId, cancellationToken);
        if (emails.Count > 0 && (user?.Email is not { } current || !emails.Contains(current)))
        {
            var owners = await db.Users.Where(u => u.Email != null && emails.Contains(u.Email)).ToListAsync(cancellationToken);
            user = owners.MinBy(owner => Rank(emails, owner)) ?? user;
            if (user is not null && owners.Count == 0)
            {
                user.Email = emails[0];
            }
        }

        var now = time.GetUtcNow();
        if (user is null)
        {
            user = new User { Id = Guid.CreateVersion7(), DisplayName = displayName, Email = emails.Count > 0 ? emails[0] : null, CreatedAt = now };
            db.Users.Add(user);
        }

        if (login is null)
        {
            db.UserLogins.Add(new UserLogin { Provider = provider, Subject = subject, UserId = user.Id, CreatedAt = now });
        }
        else
        {
            login.UserId = user.Id;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return user;
    }

    private static int Rank(IReadOnlyList<string> emails, User owner) =>
        emails.TakeWhile(email => email != owner.Email).Count();
}
