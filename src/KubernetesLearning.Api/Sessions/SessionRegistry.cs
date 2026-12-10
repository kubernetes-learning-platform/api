using KubernetesLearning.Api.Persistence;
using KubernetesLearning.SandboxClient;
using KubernetesLearning.V1;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

public sealed class SessionRegistry(
    ISandboxSessionFactory sandboxes,
    EventStore store,
    TimeProvider time,
    ILogger<LiveSession> logger) : IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Task<LiveSession>> sessions = [];
    private bool disposed;

    public async Task<LiveSession> GetOrOpenAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        TaskCompletionSource<LiveSession>? opening = null;
        Task<LiveSession>? existing;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!sessions.TryGetValue(session.Id, out existing))
            {
                opening = new TaskCompletionSource<LiveSession>(TaskCreationOptions.RunContinuationsAsynchronously);
                sessions[session.Id] = opening.Task;
            }
        }

        if (opening is null)
        {
            return await existing!.WaitAsync(cancellationToken);
        }

        try
        {
            var live = await LiveSession.OpenAsync(session, sandboxes, store, time, logger, CancellationToken.None);
            opening.SetResult(live);
            return live;
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                sessions.Remove(session.Id);
            }

            opening.SetException(exception);
            throw;
        }
    }

    public async Task SessionWentLiveAsync(Guid sessionId, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        if (await FindAsync(sessionId) is { } live)
        {
            await live.GoLiveAsync(startedAt, cancellationToken);
        }
    }

    public async Task SessionEndedAsync(Guid sessionId, SessionEndReason reason)
    {
        Task<LiveSession>? opening;
        lock (gate)
        {
            if (!sessions.Remove(sessionId, out opening))
            {
                return;
            }
        }

        if (await CompletedAsync(opening) is not { } live)
        {
            return;
        }

        try
        {
            await live.EndAsync(reason);
        }
        finally
        {
            await live.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        List<Task<LiveSession>> all;
        lock (gate)
        {
            disposed = true;
            all = [.. sessions.Values];
            sessions.Clear();
        }

        foreach (var opening in all)
        {
            if (await CompletedAsync(opening) is { } live)
            {
                await live.DisposeAsync();
            }
        }
    }

    private async Task<LiveSession?> FindAsync(Guid sessionId)
    {
        Task<LiveSession>? opening;
        lock (gate)
        {
            if (!sessions.TryGetValue(sessionId, out opening))
            {
                return null;
            }
        }

        return await CompletedAsync(opening);
    }

    private static async Task<LiveSession?> CompletedAsync(Task<LiveSession> opening)
    {
        try
        {
            return await opening;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
