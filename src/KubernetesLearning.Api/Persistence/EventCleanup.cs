using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Persistence;

public sealed partial class EventCleanup(
    IServiceScopeFactory scopes,
    EventRetention retention,
    TimeProvider time,
    ILogger<EventCleanup> logger) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, time);
        do
        {
            if (await Attempt.RunUntilCancelledAsync(() => CleanAsync(stoppingToken), stoppingToken) is { } failure)
            {
                LogCleanupFailed(logger, failure);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CleanAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var endedBefore = time.GetUtcNow() - retention.KeepFor;
        var sessionIds = await db.Sessions.AsNoTracking()
            .Where(s => s.Status == SessionState.Ended || s.Status == SessionState.Failed)
            .Where(s => (s.EndedAt ?? s.CreatedAt) < endedBefore)
            .Where(s => db.SessionEvents.Any(e => e.SessionId == s.Id))
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
        foreach (var sessionId in sessionIds)
        {
            var deleted = await db.SessionEvents.Where(e => e.SessionId == sessionId).ExecuteDeleteAsync(cancellationToken);
            LogCleaned(logger, sessionId, deleted);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} old events of session {SessionId}")]
    private static partial void LogCleaned(ILogger logger, Guid sessionId, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not delete old session events")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception);
}
