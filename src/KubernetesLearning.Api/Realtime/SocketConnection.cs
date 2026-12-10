using System.Net.WebSockets;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

// One browser socket on a live session. The send loop is the only writer to the socket and the receive loop the
// only reader, which is all a WebSocket allows at once.
public sealed partial class SocketConnection : IDisposable
{
    // Messages waiting to be sent. A socket that falls this far behind is closed, and the browser reconnects.
    public const int QueueCapacity = 1024;
    public const int MaxFrameBytes = 64 * 1024;

    // Registered close code 1013: the server is overloaded, so try again later.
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
            // The browser closed, or broke the protocol: stop sending and answer with a close frame.
            CloseNow(WebSocketCloseStatus.NormalClosure, "");
        }

        await sending;
        await session.Events.UnsubscribeAsync(this);

        // The close frame is out. Give the browser a moment to answer it, then drop the connection.
        if (await Task.WhenAny(receiving, Task.Delay(closeTimeout, time, CancellationToken.None)) != receiving)
        {
            await abort.CancelAsync();
        }

        await receiving;
    }

    // Queues a session message. A full queue means the browser stopped reading, so the socket closes.
    public void Enqueue(OutgoingFrame frame)
    {
        if (!queue.Writer.TryWrite(frame))
        {
            CloseNow(TryAgainLater, "The connection fell too far behind. Reconnect.");
        }
    }

    // Sends what's already queued, then closes.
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

    // The first reason to close wins.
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

            // The first message on every socket is the session's status. It's for this socket only, so its seq is 0.
            await SendAsync(new ServerMessage
            {
                At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
                Actor = Actor.System,
                SessionStatus = subscription.Status,
            }.ToByteArray(), cancellationToken);
            await session.SocketJoinedAsync(cancellationToken);

            var sent = subscription.LastSeq;
            await foreach (var frame in queue.Reader.ReadAllAsync(reading.Token))
            {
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
            // Closing now, or the connection is gone.
        }
        catch (WebSocketException)
        {
            // The browser went away mid-send.
            return;
        }

        await CloseOutputAsync();
    }

    // Null once the session has ended, including when it ended a moment ago and was cleaned up.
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
            // The connection is being dropped.
        }
        catch (WebSocketException exception)
        {
            LogReceiveFailed(logger, session.Id, exception);
        }
    }

    // Milestone 1 answers every message with UNAVAILABLE.
    private void Handle(ClientMessage message) => Reply(ErrorCode.Unavailable, "Not available yet.");

    // An answer to this socket only, outside the session's sequence.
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
            // The browser is already gone.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Socket on session {SessionId} failed while receiving")]
    private static partial void LogReceiveFailed(ILogger logger, Guid sessionId, Exception exception);
}
