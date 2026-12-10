using System.Net.WebSockets;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

// Gives each message of one session the next seq and queues it on every open socket of that session.
// One gate covers both steps, so every socket gets the session's messages in seq order.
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

    // Adds a socket. It is queued every message after LastSeq, and Status is the session's status as of LastSeq.
    // Returns null once the session has closed.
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
            // The session already ended and dropped every socket.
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

    // Lets every socket send what's already queued for it, then close. Later messages and sockets are refused.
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

// A serialized ServerMessage. Seq 0 marks a message for one socket only, which isn't part of the session's sequence.
public readonly record struct OutgoingFrame(ulong Seq, ReadOnlyMemory<byte> Bytes);
