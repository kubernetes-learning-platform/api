using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Provisioning;

public sealed class FakeProvisioner(
    IServiceScopeFactory scopes,
    SessionRegistry registry,
    SessionBoot boot,
    FakeQueueSettings settings) : ISandboxProvisioner, IHostedService, IDisposable
{
    public static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim admitting = new(1, 1);

    async Task IHostedService.StartAsync(CancellationToken cancellationToken)
    {
        await boot.ResumeAsync(StartDelay, cancellationToken);
        await AdmitAsync(cancellationToken);
    }

    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<Error?> StartAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await AdmitAsync(cancellationToken);
        return null;
    }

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
                boot.Start(sessionId, StartDelay);
            }

            await registry.SendQueuePositionsAsync(cancellationToken);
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
            var moved = await db.Sessions
                .Where(s => s.Id == sessionId && s.Status == SessionState.Queued)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Status, SessionState.Starting), cancellationToken);
            if (moved > 0)
            {
                admitted.Add(sessionId);
            }
        }

        return admitted;
    }
}
