using System.Linq.Expressions;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Provisioning;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Session = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

public sealed class SessionService(AppDbContext db, ISandboxProvisioner provisioner, SessionRegistry registry, TimeProvider time)
{
    private static readonly Error secondActiveSession = new()
    {
        Code = ErrorCode.Conflict,
        Message = "You already have an active session. End it first.",
    };

    public async Task<SessionStart> StartAsync(Guid userId, string? scenarioId, CancellationToken cancellationToken)
    {
        var session = new Session
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            ScenarioId = scenarioId,
            Status = SessionState.Queued,
            CreatedAt = time.GetUtcNow(),
        };
        db.Sessions.Add(session);

        if (await Attempt.RunAsync(() => db.SaveChangesAsync(cancellationToken), IsSecondActiveSession) is not null)
        {
            return new SessionStart(null, secondActiveSession);
        }

        if (await provisioner.StartAsync(session.Id, cancellationToken) is { } refusal)
        {
            await db.Sessions
                .Where(s => s.Id == session.Id && s.Status == SessionState.Queued)
                .ExecuteDeleteAsync(CancellationToken.None);
            return new SessionStart(null, refusal);
        }

        await db.Entry(session).ReloadAsync(cancellationToken);
        return new SessionStart(session, null);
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
        await EndWhereAsync(sessionId, s => s.UserId == userId, EndReason.Learner, cancellationToken);
        return await FindAsync(userId, sessionId, cancellationToken);
    }

    public Task<bool> EndIdleAsync(Guid sessionId, DateTimeOffset quietSince, CancellationToken cancellationToken) =>
        EndWhereAsync(sessionId, s => (s.LastInputAt ?? s.StartedAt) < quietSince, EndReason.Idle, cancellationToken);

    public Task<bool> EndExpiredAsync(Guid sessionId, DateTimeOffset startedBefore, CancellationToken cancellationToken) =>
        EndWhereAsync(sessionId, s => s.StartedAt < startedBefore, EndReason.MaxLifetime, cancellationToken);

    private async Task<bool> EndWhereAsync(
        Guid sessionId, Expression<Func<Session, bool>> condition, EndReason reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var ended = await db.Sessions
            .Where(s => s.Id == sessionId)
            .Where(s => s.Status == SessionState.Queued || s.Status == SessionState.Starting
                || s.Status == SessionState.Live || s.Status == SessionState.Reconnecting)
            .Where(condition)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, SessionState.Ended)
                    .SetProperty(s => s.EndReason, reason)
                    .SetProperty(s => s.EndedAt, now),
                cancellationToken);
        if (ended == 0)
        {
            return false;
        }

        await provisioner.TeardownAsync(sessionId, cancellationToken);
        await registry.SessionEndedAsync(sessionId, SessionStatuses.ToProto(reason));
        return true;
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
