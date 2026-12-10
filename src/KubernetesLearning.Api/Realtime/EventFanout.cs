using System.Net.WebSockets;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed class EventFanout(SessionStatus initialStatus, TimeProvider time) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<SocketConnection> sockets = [];
    private SessionStatus status = initialStatus;
    private ulong lastSeq;
    private bool closed;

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
            var frame = new OutgoingFrame(message.Seq, message.ToByteArray());
            lastSeq = message.Seq;
            if (message.BodyCase == ServerMessage.BodyOneofCase.SessionStatus)
            {
                status = message.SessionStatus;
            }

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
            return new Subscription(lastSeq, status.Clone());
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

public sealed record Subscription(ulong LastSeq, SessionStatus Status);

public readonly record struct OutgoingFrame(ulong Seq, ReadOnlyMemory<byte> Bytes);
