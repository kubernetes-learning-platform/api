using System.Net.WebSockets;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed partial class SocketConnection : IDisposable
{
    public const int QueueCapacity = 1024;
    public const int MaxFrameBytes = 64 * 1024;

    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;
    private static readonly TimeSpan closeTimeout = TimeSpan.FromSeconds(5);

    private readonly WebSocket socket;
    private readonly LiveSession session;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Channel<OutgoingFrame> queue = Channel.CreateBounded<OutgoingFrame>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource closeNow = new();
    private readonly Lock closeGate = new();
    private WebSocketCloseStatus? closeStatus;
    private string closeReason = "";

    public SocketConnection(WebSocket socket, LiveSession session, TimeProvider time, ILogger logger)
    {
        this.socket = socket;
        this.session = session;
        this.time = time;
        this.logger = logger;
    }

    public async Task RunAsync(CancellationToken appStopping, CancellationToken requestAborted)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var stopping = appStopping.Register(() => CloseNow(WebSocketCloseStatus.EndpointUnavailable, "The server is restarting."));

        var receiving = ReceiveLoopAsync(abort.Token);
        var sending = SendLoopAsync(abort.Token);
        if (await Task.WhenAny(receiving, sending) == receiving)
        {
            CloseNow(WebSocketCloseStatus.NormalClosure, "");
        }

        await sending;
        await session.Events.UnsubscribeAsync(this);

        if (await Task.WhenAny(receiving, Task.Delay(closeTimeout, time, CancellationToken.None)) != receiving)
        {
            await abort.CancelAsync();
        }

        await receiving;
    }

    public void Enqueue(OutgoingFrame frame)
    {
        if (!queue.Writer.TryWrite(frame))
        {
            CloseNow(TryAgainLater, "The connection fell too far behind. Reconnect.");
        }
    }

    public void Complete(WebSocketCloseStatus status, string reason)
    {
        SetClose(status, reason);
        queue.Writer.TryComplete();
    }

    public void Dispose() => closeNow.Dispose();

    private void CloseNow(WebSocketCloseStatus status, string reason)
    {
        SetClose(status, reason);
        queue.Writer.TryComplete();
        closeNow.Cancel();
    }

    private void SetClose(WebSocketCloseStatus status, string reason)
    {
        lock (closeGate)
        {
            if (closeStatus is null)
            {
                closeStatus = status;
                closeReason = reason;
            }
        }
    }

    private async Task SendLoopAsync(CancellationToken cancellationToken)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closeNow.Token);
        try
        {
            var subscription = await SubscribeAsync(cancellationToken);
            if (subscription is null)
            {
                SetClose(WebSocketCloseStatus.NormalClosure, "The session has ended.");
                await CloseOutputAsync();
                return;
            }

            await SendAsync(new ServerMessage
            {
                At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
                Actor = Actor.System,
                SessionStatus = subscription.Status,
            }.ToByteArray(), cancellationToken);

            var startAfter = subscription.SnapshotSeq is { } snapshotSeq ? snapshotSeq - 1 : 0;
            await ReplayAsync(startAfter, subscription.LastSeq, reading.Token, cancellationToken);
            var sent = subscription.LastSeq;

            await foreach (var frame in queue.Reader.ReadAllAsync(reading.Token))
            {
                if (frame.ResyncAfter is { } afterSeq)
                {
                    var lastSeq = await session.Events.LastSeqAsync(reading.Token);
                    await ReplayAsync(afterSeq, lastSeq, reading.Token, cancellationToken);
                    sent = lastSeq;
                    continue;
                }

                if (frame.Seq != 0 && frame.Seq <= sent)
                {
                    continue;
                }

                await SendAsync(frame.Bytes, cancellationToken);
                sent = Math.Max(sent, frame.Seq);
            }
        }
        catch (OperationCanceledException) when (reading.IsCancellationRequested)
        {
        }
        catch (WebSocketException)
        {
            return;
        }

        await CloseOutputAsync();
    }

    private async Task ReplayAsync(ulong afterSeq, ulong upToSeq, CancellationToken stop, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var payload in session.Events.Store.ReadAsync(session.Id, afterSeq, upToSeq, stop))
            {
                await SendAsync(payload, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or WebSocketException))
        {
            LogReplayFailed(logger, session.Id, exception);
            CloseNow(WebSocketCloseStatus.InternalServerError, "The event log can't be read. Reconnect.");
        }
    }

    private async Task<Subscription?> SubscribeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await session.Events.SubscribeAsync(this, cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var frame = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                switch (result.MessageType)
                {
                    case WebSocketMessageType.Close:
                        return;
                    case WebSocketMessageType.Text:
                        SetClose(WebSocketCloseStatus.InvalidMessageType, "Frames are binary ClientMessages.");
                        return;
                }

                if (frame.Length + result.Count > MaxFrameBytes)
                {
                    SetClose(WebSocketCloseStatus.MessageTooBig, "The frame is too big.");
                    return;
                }

                frame.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                ClientMessage message;
                try
                {
                    message = ClientMessage.Parser.ParseFrom(frame.GetBuffer(), 0, (int)frame.Length);
                }
                catch (InvalidProtocolBufferException)
                {
                    Reply(ErrorCode.InvalidArgument, "The frame isn't a ClientMessage.");
                    continue;
                }
                finally
                {
                    frame.SetLength(0);
                }

                Handle(message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (WebSocketException exception)
        {
            LogReceiveFailed(logger, session.Id, exception);
        }
    }

    private void Handle(ClientMessage message)
    {
        if (message.BodyCase == ClientMessage.BodyOneofCase.Resync)
        {
            Enqueue(new OutgoingFrame(0, ReadOnlyMemory<byte>.Empty, message.Resync.AfterSeq));
            return;
        }

        Reply(ErrorCode.Unavailable, "Not available yet.");
    }

    private void Reply(ErrorCode code, string text) =>
        Enqueue(new OutgoingFrame(0, new ServerMessage
        {
            At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            Actor = Actor.System,
            Error = new Error { Code = code, Message = text },
        }.ToByteArray()));

    private ValueTask SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken) =>
        socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);

    private async Task CloseOutputAsync()
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }

        WebSocketCloseStatus status;
        string reason;
        lock (closeGate)
        {
            status = closeStatus ?? WebSocketCloseStatus.NormalClosure;
            reason = closeReason;
        }

        using var timeout = new CancellationTokenSource(closeTimeout, time);
        try
        {
            await socket.CloseOutputAsync(status, reason, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Socket on session {SessionId} failed while receiving")]
    private static partial void LogReceiveFailed(ILogger logger, Guid sessionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Couldn't replay the event log of session {SessionId}")]
    private static partial void LogReplayFailed(ILogger logger, Guid sessionId, Exception exception);
}
