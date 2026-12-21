using System.Linq.Expressions;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Sessions;

public sealed partial class IdleReaper(
    IServiceScopeFactory scopes,
    SessionActivity activity,
    SessionLimits limits,
    TimeProvider time,
    ILogger<IdleReaper> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (await Attempt.RunUntilCancelledAsync(() => ReapAsync(stoppingToken), stoppingToken) is { } failure)
            {
                LogReapFailed(logger, failure);
            }
        }
    }

    private async Task ReapAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sessions = scope.ServiceProvider.GetRequiredService<SessionService>();
        await SaveInputsAsync(db, cancellationToken);

        var now = time.GetUtcNow();
        var startedBefore = now - limits.MaxLifetime;
        foreach (var sessionId in await RunningAsync(db, s => s.StartedAt < startedBefore, cancellationToken))
        {
            if (await sessions.EndExpiredAsync(sessionId, startedBefore, cancellationToken))
            {
                LogEnded(logger, sessionId, EndReason.MaxLifetime);
            }
        }

        var quietSince = now - limits.IdleTime;
        foreach (var sessionId in await RunningAsync(db, s => (s.LastInputAt ?? s.StartedAt) < quietSince, cancellationToken))
        {
            if (await sessions.EndIdleAsync(sessionId, quietSince, cancellationToken))
            {
                LogEnded(logger, sessionId, EndReason.Idle);
            }
        }
    }

    private async Task SaveInputsAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        foreach (var (sessionId, at) in activity.TakeInputs())
        {
            await db.Sessions
                .Where(s => s.Id == sessionId && (s.LastInputAt == null || s.LastInputAt < at))
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.LastInputAt, at), cancellationToken);
        }
    }

    private static Task<List<Guid>> RunningAsync(
        AppDbContext db,
        Expression<Func<Session, bool>> condition,
        CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking()
            .Where(s => s.Status == SessionState.Live || s.Status == SessionState.Reconnecting)
            .Where(condition)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ended session {SessionId}: {Reason}")]
    private static partial void LogEnded(ILogger logger, Guid sessionId, EndReason reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not end idle and expired sessions")]
    private static partial void LogReapFailed(ILogger logger, Exception exception);
}
