using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Provisioning;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace KubernetesLearning.Api.Sessions;

/// <summary>
/// Starts, finds and ends sessions. Every lookup is scoped to the signed-in user, so a session is only
/// visible to its owner.
/// </summary>
public sealed class SessionService(AppDbContext db, ISandboxProvisioner provisioner, TimeProvider time)
{
    /// <summary>
    /// Starts a blank-cluster session, or returns null when the user already has an active one.
    /// </summary>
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

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: AppDbContext.OneActiveSessionIndex,
        })
        {
            return null;
        }

        await provisioner.StartAsync(session.Id, cancellationToken);
        await db.Entry(session).ReloadAsync(cancellationToken);
        return session;
    }

    /// <summary>The user's sessions, newest first.</summary>
    public Task<List<Session>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync(cancellationToken);

    /// <summary>One of the user's sessions, or null when it doesn't exist or belongs to someone else.</summary>
    public Task<Session?> FindAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, cancellationToken);

    /// <summary>
    /// Ends one of the user's sessions because the learner asked to. Ending a session that has already
    /// ended changes nothing. Returns null when the session isn't the user's.
    /// </summary>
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
        }

        return await FindAsync(userId, sessionId, cancellationToken);
    }
}
