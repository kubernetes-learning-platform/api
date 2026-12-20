using System.Runtime.CompilerServices;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;

namespace KubernetesLearning.Api.Persistence;

public sealed class EventStore(IServiceScopeFactory scopes)
{
    public const int PageSize = 200;
    public const int TerminalHistoryRows = 200;
    public static readonly string SnapshotKind = KindOf(ServerMessage.BodyOneofCase.TopologySnapshot);
    public static readonly string TerminalOutputKind = KindOf(ServerMessage.BodyOneofCase.TerminalOutput);

    public async Task AppendAsync(Guid sessionId, ServerMessage message, byte[] payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SessionEvents.Add(new SessionEvent
        {
            SessionId = sessionId,
            Seq = checked((long)message.Seq),
            At = message.At.ToDateTimeOffset(),
            Kind = KindOf(message.BodyCase),
            Payload = payload,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<(ulong LastSeq, ulong? SnapshotSeq)> ReadPositionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = db.SessionEvents.AsNoTracking().Where(e => e.SessionId == sessionId);
        var lastSeq = await events.MaxAsync(e => (long?)e.Seq, cancellationToken);
        var snapshotSeq = await events.Where(e => e.Kind == SnapshotKind).MaxAsync(e => (long?)e.Seq, cancellationToken);
        return ((ulong)(lastSeq ?? 0), snapshotSeq is { } seq ? (ulong)seq : null);
    }

    public async IAsyncEnumerable<byte[]> ReadAsync(
        Guid sessionId, ulong afterSeq, ulong upToSeq, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var after = checked((long)afterSeq);
        var upTo = checked((long)upToSeq);
        while (after < upTo)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var page = await db.SessionEvents.AsNoTracking()
                .Where(e => e.SessionId == sessionId && e.Seq > after && e.Seq <= upTo)
                .OrderBy(e => e.Seq)
                .Take(PageSize)
                .Select(e => new { e.Seq, e.Payload })
                .ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                yield break;
            }

            foreach (var row in page)
            {
                yield return row.Payload;
            }

            after = page[^1].Seq;
        }
    }

    public async IAsyncEnumerable<byte[]> ReadTerminalHistoryAsync(
        Guid sessionId, ulong upToSeq, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var upTo = checked((long)upToSeq);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var newestFirst = await db.SessionEvents.AsNoTracking()
            .Where(e => e.SessionId == sessionId && e.Kind == TerminalOutputKind && e.Seq <= upTo)
            .OrderByDescending(e => e.Seq)
            .Take(TerminalHistoryRows)
            .Select(e => e.Payload)
            .ToListAsync(cancellationToken);
        for (var i = newestFirst.Count - 1; i >= 0; i--)
        {
            yield return newestFirst[i];
        }
    }

    private static string KindOf(ServerMessage.BodyOneofCase body) =>
        ServerMessage.Descriptor.FindFieldByNumber((int)body)?.Name ?? "none";
}
