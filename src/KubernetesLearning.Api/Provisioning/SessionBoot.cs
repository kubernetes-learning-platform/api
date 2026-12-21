using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using Microsoft.EntityFrameworkCore;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Provisioning;

public sealed partial class SessionBoot(
    IServiceScopeFactory scopes,
    SessionRegistry registry,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<SessionBoot> logger)
{
    public async Task ResumeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var starting = await db.Sessions.AsNoTracking()
            .Where(s => s.Status == SessionState.Starting)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
        foreach (var sessionId in starting)
        {
            Start(sessionId, delay);
        }
    }

    public void Start(Guid sessionId, TimeSpan delay) => _ = BootLaterAsync(sessionId, delay);

    private async Task BootLaterAsync(Guid sessionId, TimeSpan delay)
    {
        var stopping = lifetime.ApplicationStopping;
        if (await Attempt.RunUntilCancelledAsync(() => BootAsync(sessionId, delay, stopping), stopping) is { } failure)
        {
            LogBootFailed(logger, sessionId, failure);
        }
    }

    private async Task BootAsync(Guid sessionId, TimeSpan delay, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, time, cancellationToken);
        if (await FindAsync(sessionId, cancellationToken) is not { Status: SessionState.Starting } session)
        {
            return;
        }

        var live = await registry.GetOrOpenAsync(session, cancellationToken);
        var current = await FindAsync(sessionId, cancellationToken);
        if (current is not { Status: SessionState.Starting })
        {
            await registry.SessionClosedAsync(sessionId, current);
            return;
        }

        if (!await live.BootAsync(current, cancellationToken))
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow();
        var moved = await db.Sessions
            .Where(s => s.Id == sessionId && s.Status == SessionState.Starting)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, SessionState.Live)
                    .SetProperty(s => s.StartedAt, now),
                cancellationToken);
        if (moved > 0)
        {
            await registry.SessionWentLiveAsync(sessionId, now, cancellationToken);
        }
    }

    private async Task<SessionEntity?> FindAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The sandbox of session {SessionId} failed to boot")]
    private static partial void LogBootFailed(ILogger logger, Guid sessionId, Exception exception);
}
