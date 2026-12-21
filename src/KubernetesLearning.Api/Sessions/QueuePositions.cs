using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Sessions;

public sealed class QueuePositions(IServiceScopeFactory scopes)
{
    public async Task<uint?> PositionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var queued = Queued(scope);
        var createdAt = await queued
            .Where(s => s.Id == sessionId)
            .Select(s => (DateTimeOffset?)s.CreatedAt)
            .SingleOrDefaultAsync(cancellationToken);
        if (createdAt is not { } mine)
        {
            return null;
        }

        return (uint)await queued.CountAsync(s => s.CreatedAt < mine, cancellationToken);
    }

    public async Task<List<Guid>> InOrderAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await Queued(scope)
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
    }

    private static IQueryable<Session> Queued(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Sessions.AsNoTracking()
            .Where(s => s.Status == SessionState.Queued);
}
