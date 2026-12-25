using System.Net.WebSockets;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed partial class SocketConnection : IDisposable
{
    public const int QueueCapacity = 1024;
    public const int MaxFrameBytes = 64 * 1024;

    private const WebSocketCloseStatus TryAgainLater = (WebSocketCloseStatus)1013;
    private static readonly TimeSpan closeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan heartbeatInterval = TimeSpan.FromSeconds(10);

    private readonly WebSocket socket;
    private readonly LiveSession session;
    private readonly SessionActivity activity;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly Channel<OutgoingFrame> queue = Channel.CreateBounded<OutgoingFrame>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource closeNow = new();
    private readonly Lock closeGate = new();
    private WebSocketCloseStatus? closeStatus;
    private string closeReason = "";

    public SocketConnection(WebSocket socket, LiveSession session, SessionActivity activity, TimeProvider time, ILogger logger)
    {
        this.socket = socket;
        this.session = session;
        this.activity = activity;
        this.time = time;
        this.logger = logger;
    }

    public async Task RunAsync(CancellationToken appStopping, CancellationToken requestAborted)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        using var stopping = appStopping.Register(() => CloseNow(WebSocketCloseStatus.EndpointUnavailable, "The server is restarting."));

        var receiving = ReceiveLoopAsync(abort.Token);
        var sending = SendLoopAsync(abort.Token);
        using var heartbeat = time.CreateTimer(_ => SendHeartbeat(), null, heartbeatInterval, heartbeatInterval);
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
        var failure = await Attempt.RunAsync(
            () => SendUntilClosedAsync(reading.Token, cancellationToken),
            error => error is WebSocketException
                || (error is OperationCanceledException && reading.IsCancellationRequested));
        if (failure is not WebSocketException)
        {
            await CloseOutputAsync();
        }
    }

    private async Task SendUntilClosedAsync(CancellationToken reading, CancellationToken cancellationToken)
    {
        if (await SubscribeAsync(cancellationToken) is not { } subscription)
        {
            SetClose(WebSocketCloseStatus.NormalClosure, "The session has ended.");
            return;
        }

        await SendAsync(new ServerMessage
        {
            At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            Actor = Actor.System,
            SessionStatus = subscription.Status,
        }.ToByteArray(), cancellationToken);

        var startAfter = subscription.SnapshotSeq is { } snapshotSeq ? snapshotSeq - 1 : 0;
        if (startAfter > 0)
        {
            await SendLoggedAsync(session.Events.Store.ReadTerminalHistoryAsync(session.Id, startAfter, reading), cancellationToken);
        }

        await ReplayAsync(startAfter, subscription.LastSeq, reading, cancellationToken);
        var sent = subscription.LastSeq;

        await foreach (var frame in queue.Reader.ReadAllAsync(reading))
        {
            if (frame.ResyncAfter is { } afterSeq)
            {
                var lastSeq = await session.Events.LastSeqAsync(reading);
                await ReplayAsync(afterSeq, lastSeq, reading, cancellationToken);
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

    private Task ReplayAsync(ulong afterSeq, ulong upToSeq, CancellationToken stop, CancellationToken cancellationToken) =>
        SendLoggedAsync(session.Events.Store.ReadAsync(session.Id, afterSeq, upToSeq, stop), cancellationToken);

    private async Task SendLoggedAsync(IAsyncEnumerable<byte[]> payloads, CancellationToken cancellationToken)
    {
        var failure = await Attempt.RunAsync(
            async () =>
            {
                await foreach (var payload in payloads)
                {
                    await SendAsync(payload, cancellationToken);
                }
            },
            error => error is not (OperationCanceledException or WebSocketException));
        if (failure is not null)
        {
            LogReplayFailed(logger, session.Id, failure);
            CloseNow(WebSocketCloseStatus.InternalServerError, "The event log can't be read. Reconnect.");
        }
    }

    private async Task<Subscription?> SubscribeAsync(CancellationToken cancellationToken)
    {
        Subscription? subscription = null;
        await Attempt.RunAsync<ObjectDisposedException>(
            async () => subscription = await session.Events.SubscribeAsync(this, cancellationToken));
        return subscription;
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var failure = await Attempt.RunAsync(
            () => ReceiveUntilClosedAsync(cancellationToken),
            error => error is WebSocketException
                || (error is OperationCanceledException && cancellationToken.IsCancellationRequested));
        if (failure is WebSocketException)
        {
            LogReceiveFailed(logger, session.Id, failure);
        }
    }

    private async Task ReceiveUntilClosedAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var frame = new MemoryStream();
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

            var message = new ClientMessage();
            var invalid = Attempt.Run<InvalidProtocolBufferException>(
                () => message.MergeFrom(frame.GetBuffer().AsSpan(0, (int)frame.Length)));
            frame.SetLength(0);
            if (invalid is null)
            {
                await HandleAsync(message, cancellationToken);
            }
            else
            {
                Reply(new Error { Code = ErrorCode.InvalidArgument, Message = "The frame isn't a ClientMessage." });
            }
        }
    }

    private async Task HandleAsync(ClientMessage message, CancellationToken cancellationToken)
    {
        switch (message.BodyCase)
        {
            case ClientMessage.BodyOneofCase.Resync:
                Enqueue(new OutgoingFrame(0, ReadOnlyMemory<byte>.Empty, message.Resync.AfterSeq));
                return;
            case ClientMessage.BodyOneofCase.TerminalInput:
                activity.InputReceived(session.Id);
                await ForwardAsync(() => session.WriteTerminalAsync(LiveSession.MainTerminal, message.TerminalInput.Data, cancellationToken));
                return;
            case ClientMessage.BodyOneofCase.TerminalResize:
                await ForwardAsync(() => session.ResizeTerminalAsync(
                    LiveSession.MainTerminal, message.TerminalResize.Cols, message.TerminalResize.Rows, cancellationToken));
                return;
            default:
                Reply(new Error { Code = ErrorCode.Unavailable, Message = "Not available yet." });
                return;
        }
    }

    private async Task ForwardAsync(Func<Task<Error?>> send)
    {
        Error? refusal = null;
        await Attempt.RunAsync<ObjectDisposedException>(async () => refusal = await send());
        if (refusal is not null)
        {
            Reply(refusal);
        }
    }

    private void Reply(Error error) =>
        Enqueue(new OutgoingFrame(0, new ServerMessage
        {
            At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            Actor = Actor.System,
            Error = error,
        }.ToByteArray()));

    private void SendHeartbeat() =>
        queue.Writer.TryWrite(new OutgoingFrame(0, new ServerMessage
        {
            At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            Actor = Actor.System,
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
        await Attempt.RunAsync<WebSocketException, OperationCanceledException>(
            () => socket.CloseOutputAsync(status, reason, timeout.Token));
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Socket on session {SessionId} failed while receiving")]
    private static partial void LogReceiveFailed(ILogger logger, Guid sessionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Couldn't replay the event log of session {SessionId}")]
    private static partial void LogReplayFailed(ILogger logger, Guid sessionId, Exception exception);
}
