using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using Microsoft.EntityFrameworkCore;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Provisioning;

public sealed partial class FakeProvisioner(
    IServiceScopeFactory scopes,
    SessionRegistry registry,
    QueuePositions positions,
    FakeQueueSettings settings,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<FakeProvisioner> logger) : ISandboxProvisioner, IHostedService, IDisposable
{
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim admitting = new(1, 1);

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var starting = await db.Sessions.AsNoTracking()
                .Where(s => s.Status == SessionState.Starting)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken);
            foreach (var sessionId in starting)
            {
                _ = BootLaterAsync(sessionId);
            }
        }

        await AdmitAsync(cancellationToken);
    }

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(Guid sessionId, CancellationToken cancellationToken) => AdmitAsync(cancellationToken);

    public Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken) => AdmitAsync(cancellationToken);

    public void Dispose() => admitting.Dispose();

    private async Task AdmitAsync(CancellationToken cancellationToken)
    {
        await admitting.WaitAsync(cancellationToken);
        try
        {
            foreach (var sessionId in await AdmitFreeAsync(cancellationToken))
            {
                await registry.SessionStartingAsync(sessionId, cancellationToken);
                _ = BootLaterAsync(sessionId);
            }

            var waiting = await positions.InOrderAsync(cancellationToken);
            for (var position = 0; position < waiting.Count; position++)
            {
                await registry.SessionQueuedAsync(waiting[position], (uint)position, cancellationToken);
            }
        }
        finally
        {
            admitting.Release();
        }
    }

    private async Task<List<Guid>> AdmitFreeAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var free = int.MaxValue;
        if (settings.Capacity is { } capacity)
        {
            var busy = await db.Sessions.CountAsync(
                s => s.Status == SessionState.Starting || s.Status == SessionState.Live || s.Status == SessionState.Reconnecting,
                cancellationToken);
            free = Math.Max(0, capacity - busy);
        }

        var admitted = new List<Guid>();
        if (free == 0)
        {
            return admitted;
        }

        var next = await db.Sessions.AsNoTracking()
            .Where(s => s.Status == SessionState.Queued)
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .Select(s => s.Id)
            .Take(free)
            .ToListAsync(cancellationToken);
        foreach (var sessionId in next)
        {
            var (moved, _) = await MoveAsync(sessionId, SessionState.Queued, SessionState.Starting, cancellationToken);
            if (moved > 0)
            {
                admitted.Add(sessionId);
            }
        }

        return admitted;
    }

    private async Task BootLaterAsync(Guid sessionId)
    {
        var stopping = lifetime.ApplicationStopping;
        if (await Attempt.RunUntilCancelledAsync(() => BootAsync(sessionId, stopping), stopping) is { } failure)
        {
            LogBootFailed(logger, sessionId, failure);
        }
    }

    private async Task BootAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await Task.Delay(StartDelay, time, cancellationToken);
        if (await FindAsync(sessionId, cancellationToken) is not { Status: SessionState.Starting } session)
        {
            return;
        }

        var live = await registry.GetOrOpenAsync(session, cancellationToken);
        var current = await FindAsync(sessionId, cancellationToken);
        if (current is not { Status: SessionState.Starting })
        {
            await registry.SessionEndedAsync(
                sessionId, current?.EndReason is { } reason ? SessionStatuses.ToProto(reason) : V1.SessionEndReason.Unspecified);
            return;
        }

        if (!await live.BootAsync(cancellationToken))
        {
            return;
        }

        var (moved, at) = await MoveAsync(sessionId, SessionState.Starting, SessionState.Live, cancellationToken);
        if (moved > 0)
        {
            await registry.SessionWentLiveAsync(sessionId, at, cancellationToken);
        }
    }

    private async Task<SessionEntity?> FindAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
    }

    private async Task<(int Moved, DateTimeOffset At)> MoveAsync(
        Guid sessionId, SessionState from, SessionState to, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow();
        var moved = await db.Sessions
            .Where(s => s.Id == sessionId && s.Status == from)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, to)
                    .SetProperty(s => s.StartedAt, s => to == SessionState.Live ? now : s.StartedAt),
                cancellationToken);
        return (moved, now);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Fake sandbox for session {SessionId} failed to boot")]
    private static partial void LogBootFailed(ILogger logger, Guid sessionId, Exception exception);
}
