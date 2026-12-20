using System.Net.WebSockets;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed partial class EventFanout : IDisposable
{
    public const int TerminalBatchBytes = 32 * 1024;

    public static readonly TimeSpan TerminalBatchWindow = TimeSpan.FromMilliseconds(50);

    private readonly Guid sessionId;
    private readonly EventStore store;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly TopologyCache topology;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<SocketConnection> sockets = [];
    private SessionStatus status;
    private ulong lastSeq;
    private bool closed;

    private EventFanout(
        Guid sessionId, SessionStatus status, ulong lastSeq, ulong? snapshotSeq, EventStore store, TimeProvider time, ILogger logger)
    {
        this.sessionId = sessionId;
        this.status = status;
        this.lastSeq = lastSeq;
        this.store = store;
        this.time = time;
        this.logger = logger;
        topology = new TopologyCache(snapshotSeq);
    }

    public static async Task<EventFanout> OpenAsync(
        Guid sessionId, SessionStatus status, EventStore store, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        var (lastSeq, snapshotSeq) = await store.ReadPositionAsync(sessionId, cancellationToken);
        return new EventFanout(sessionId, status, lastSeq, snapshotSeq, store, time, logger);
    }

    public EventStore Store => store;

    public async Task RelayTerminalOutputAsync(ChannelReader<ByteString> output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        using var batch = new MemoryStream();
        while (await output.WaitToReadAsync(cancellationToken))
        {
            await Task.Delay(TerminalBatchWindow, time, cancellationToken);
            while (batch.Length < TerminalBatchBytes && output.TryRead(out var chunk))
            {
                chunk.WriteTo(batch);
            }

            var message = new ServerMessage
            {
                Actor = Actor.Learner,
                TerminalOutput = new TerminalOutput { Data = ByteString.CopyFrom(batch.GetBuffer(), 0, (int)batch.Length) },
            };
            batch.SetLength(0);
            if (await Attempt.RunAsync(
                () => PublishAsync(message, cancellationToken), error => error is not OperationCanceledException) is { } failure)
            {
                LogTerminalOutputLost(logger, sessionId, failure);
            }
        }
    }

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
        if (await Attempt.RunAsync<ObjectDisposedException>(() => gate.WaitAsync(CancellationToken.None)) is not null)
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not store a batch of terminal output of session {SessionId}")]
    private static partial void LogTerminalOutputLost(ILogger logger, Guid sessionId, Exception exception);
}
