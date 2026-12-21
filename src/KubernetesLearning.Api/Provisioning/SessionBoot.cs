using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using Microsoft.EntityFrameworkCore;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Provisioning;

public sealed partial class SessionBoot
{
    private readonly IServiceScopeFactory scopes;
    private readonly SessionRegistry registry;
    private readonly TimeProvider time;
    private readonly IHostApplicationLifetime lifetime;
    private readonly ILogger<SessionBoot> logger;

    public SessionBoot(
        IServiceScopeFactory scopes,
        SessionRegistry registry,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILogger<SessionBoot> logger)
    {
        ArgumentNullException.ThrowIfNull(registry);
        this.scopes = scopes;
        this.registry = registry;
        this.time = time;
        this.lifetime = lifetime;
        this.logger = logger;
        registry.SandboxLost += OnSandboxLost;
    }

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

    private void OnSandboxLost(object? sender, SandboxLostEventArgs e) => _ = FailLaterAsync(e.SessionId, e.Failure);

    private async Task FailLaterAsync(Guid sessionId, string failure)
    {
        var stopping = lifetime.ApplicationStopping;
        if (await Attempt.RunUntilCancelledAsync(() => FailAsync(sessionId, failure, stopping), stopping) is { } error)
        {
            LogFailFailed(logger, sessionId, error);
        }
    }

    private async Task FailAsync(Guid sessionId, string failure, CancellationToken cancellationToken)
    {
        var text = SessionStatuses.FailureText(failure);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow();
        var failed = await db.Sessions
            .Where(s => s.Id == sessionId)
            .Where(s => s.Status == SessionState.Starting || s.Status == SessionState.Live || s.Status == SessionState.Reconnecting)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, SessionState.Failed)
                    .SetProperty(s => s.FailureMessage, text)
                    .SetProperty(s => s.EndedAt, now),
                cancellationToken);
        if (failed == 0)
        {
            return;
        }

        LogSessionFailed(logger, sessionId, text);
        await scope.ServiceProvider.GetRequiredService<ISandboxProvisioner>().TeardownAsync(sessionId, cancellationToken);
        await registry.SessionFailedAsync(sessionId, SessionStatuses.Failure(text));
    }

    private async Task<SessionEntity?> FindAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The sandbox of session {SessionId} failed to boot")]
    private static partial void LogBootFailed(ILogger logger, Guid sessionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionId} failed: {Failure}")]
    private static partial void LogSessionFailed(ILogger logger, Guid sessionId, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not mark session {SessionId} failed")]
    private static partial void LogFailFailed(ILogger logger, Guid sessionId, Exception exception);
}
