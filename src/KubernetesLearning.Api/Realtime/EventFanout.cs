using System.Net.WebSockets;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed class EventFanout : IDisposable
{
    private readonly Guid sessionId;
    private readonly EventStore store;
    private readonly TimeProvider time;
    private readonly TopologyCache topology;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<SocketConnection> sockets = [];
    private SessionStatus status;
    private ulong lastSeq;
    private bool closed;

    private EventFanout(Guid sessionId, SessionStatus status, ulong lastSeq, ulong? snapshotSeq, EventStore store, TimeProvider time)
    {
        this.sessionId = sessionId;
        this.status = status;
        this.lastSeq = lastSeq;
        this.store = store;
        this.time = time;
        topology = new TopologyCache(snapshotSeq);
    }

    public static async Task<EventFanout> OpenAsync(
        Guid sessionId, SessionStatus status, EventStore store, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var (lastSeq, snapshotSeq) = await store.ReadPositionAsync(sessionId, cancellationToken);
        return new EventFanout(sessionId, status, lastSeq, snapshotSeq, store, time);
    }

    public EventStore Store => store;

    public async Task PublishAsync(ServerMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (closed)
            {
                return;
            }

            message.Seq = lastSeq + 1;
            message.At = Timestamp.FromDateTimeOffset(time.GetUtcNow());
            var payload = message.ToByteArray();
            await store.AppendAsync(sessionId, message, payload, cancellationToken);

            lastSeq = message.Seq;
            topology.Observe(message);
            if (message.BodyCase == ServerMessage.BodyOneofCase.SessionStatus)
            {
                status = message.SessionStatus;
            }

            var frame = new OutgoingFrame(message.Seq, payload);
            foreach (var socket in sockets)
            {
                socket.Enqueue(frame);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Subscription?> SubscribeAsync(SocketConnection socket, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (closed)
            {
                return null;
            }

            sockets.Add(socket);
            return new Subscription(lastSeq, topology.SnapshotSeq, status.Clone());
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ulong> LastSeqAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return lastSeq;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task UnsubscribeAsync(SocketConnection socket)
    {
        try
        {
            await gate.WaitAsync(CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            sockets.Remove(socket);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus closeStatus, string reason)
    {
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            closed = true;
            foreach (var socket in sockets)
            {
                socket.Complete(closeStatus, reason);
            }

            sockets.Clear();
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => gate.Dispose();
}

public sealed record Subscription(ulong LastSeq, ulong? SnapshotSeq, SessionStatus Status);

public readonly record struct OutgoingFrame(ulong Seq, ReadOnlyMemory<byte> Bytes, ulong? ResyncAfter = null);
