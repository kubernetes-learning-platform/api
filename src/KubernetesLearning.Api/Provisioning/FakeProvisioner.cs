using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Provisioning;

/// <summary>
/// <c>Sandbox__Mode=Fake</c>: no broker and no sandbox. A new session goes <c>starting</c> at once and
/// <c>live</c> about two seconds later, so the UI shows both states. When the app starts, it finishes
/// sessions a restart left half-started, so they don't block their user.
/// </summary>
public sealed partial class FakeProvisioner(
    IServiceScopeFactory scopes,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<FakeProvisioner> logger) : ISandboxProvisioner, IHostedService
{
    /// <summary>How long a fake sandbox takes to start.</summary>
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        await MoveAsync(null, SessionState.Queued, SessionState.Live, cancellationToken);
        await MoveAsync(null, SessionState.Starting, SessionState.Live, cancellationToken);
    }

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StartAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await MoveAsync(sessionId, SessionState.Queued, SessionState.Starting, cancellationToken);
        _ = GoLiveLaterAsync(sessionId);
    }

    // A fake sandbox has nothing to give back.
    public Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task GoLiveLaterAsync(Guid sessionId)
    {
        var stopping = lifetime.ApplicationStopping;
        try
        {
            await Task.Delay(StartDelay, time, stopping);
            await MoveAsync(sessionId, SessionState.Starting, SessionState.Live, stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // The app is shutting down; the session stays where it is.
        }
        catch (Exception exception)
        {
            LogGoLiveFailed(logger, sessionId, exception);
        }
    }

    // Only moves sessions still in the expected state, so a session ended meanwhile stays ended.
    // A null sessionId moves every session in that state.
    private async Task MoveAsync(Guid? sessionId, SessionState from, SessionState to, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow();
        var sessions = db.Sessions.Where(s => s.Status == from);
        if (sessionId is { } id)
        {
            sessions = sessions.Where(s => s.Id == id);
        }

        await sessions
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, to)
                    .SetProperty(s => s.StartedAt, s => to == SessionState.Live ? now : s.StartedAt),
                cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Fake sandbox for session {SessionId} failed to go live")]
    private static partial void LogGoLiveFailed(ILogger logger, Guid sessionId, Exception exception);
}
