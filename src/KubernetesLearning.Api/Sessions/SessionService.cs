using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Provisioning;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace KubernetesLearning.Api.Sessions;

public sealed class SessionService(AppDbContext db, ISandboxProvisioner provisioner, SessionRegistry registry, TimeProvider time)
{
    public async Task<Session?> StartAsync(Guid userId, CancellationToken cancellationToken)
    {
        var session = new Session
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            Status = SessionState.Queued,
            CreatedAt = time.GetUtcNow(),
        };
        db.Sessions.Add(session);

        if (await Attempt.RunAsync(() => db.SaveChangesAsync(cancellationToken), IsSecondActiveSession) is not null)
        {
            return null;
        }

        await provisioner.StartAsync(session.Id, cancellationToken);
        await db.Entry(session).ReloadAsync(cancellationToken);
        return session;
    }

    public Task<List<Session>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);

    public Task<Session?> FindAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, cancellationToken);

    public async Task<Session?> EndAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var ended = await db.Sessions
            .Where(s => s.Id == sessionId && s.UserId == userId)
            .Where(s => s.Status == SessionState.Queued || s.Status == SessionState.Starting
                || s.Status == SessionState.Live || s.Status == SessionState.Reconnecting)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, SessionState.Ended)
                    .SetProperty(s => s.EndReason, EndReason.Learner)
                    .SetProperty(s => s.EndedAt, now),
                cancellationToken);

        if (ended > 0)
        {
            await provisioner.TeardownAsync(sessionId, cancellationToken);
            await registry.SessionEndedAsync(sessionId, V1.SessionEndReason.Learner);
        }

        return await FindAsync(userId, sessionId, cancellationToken);
    }

    private static bool IsSecondActiveSession(Exception failure) => failure is DbUpdateException
    {
        InnerException: PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: AppDbContext.OneActiveSessionIndex,
        },
    };
}
