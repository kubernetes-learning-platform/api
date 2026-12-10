using System.Net.WebSockets;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Realtime;
using KubernetesLearning.SandboxClient;
using KubernetesLearning.V1;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

// The running side of one session that has had a socket: its open sockets, and its sandbox once it's live.
public sealed partial class LiveSession : IAsyncDisposable
{
    private readonly ISandboxSessionFactory sandboxes;
    private readonly ILogger logger;
    private readonly string sandboxId;
    private readonly string? sandboxHost;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private ISandboxSession? sandbox;
    private Task pump = Task.CompletedTask;
    private DateTimeOffset? startedAt;
    private bool ended;

    private LiveSession(SessionEntity session, EventFanout events, ISandboxSessionFactory sandboxes, ILogger logger)
    {
        Id = session.Id;
        Events = events;
        this.sandboxes = sandboxes;
        this.logger = logger;
        // A fake sandbox has no ID of its own until Milestone 2's provisioner stores one.
        sandboxId = session.SandboxId ?? $"fake-{session.Id:N}";
        sandboxHost = session.SandboxHost;
        startedAt = session.StartedAt;
    }

    public Guid Id { get; }

    public EventFanout Events { get; }

    public static async Task<LiveSession> OpenAsync(
        SessionEntity session, ISandboxSessionFactory sandboxes, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var live = new LiveSession(session, new EventFanout(SessionStatuses.From(session), time), sandboxes, logger);
        if (session.Status is SessionState.Live or SessionState.Reconnecting)
        {
            try
            {
                await live.AttachSandboxAsync(cancellationToken);
            }
            catch
            {
                await live.DisposeAsync();
                throw;
            }
        }

        return live;
    }

    // The provisioner moved the session to live: tell the sockets, then open the sandbox.
    public async Task GoLiveAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (ended || sandbox is not null)
            {
                return;
            }

            startedAt = at;
            await Events.PublishAsync(StatusMessage(LiveStatus()), cancellationToken);
            await AttachSandboxAsync(cancellationToken);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    // Until the event log can replay the latest snapshot, a new socket gets a fresh one from the sandbox.
    // Every socket receives it, which is harmless: a snapshot replaces the whole graph.
    public async Task SocketJoinedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref sandbox) is { } current)
        {
            await current.RequestSnapshotAsync(cancellationToken);
        }
    }

    // Stops the sandbox, tells the sockets the session ended, and closes them.
    public async Task EndAsync(SessionEndReason reason)
    {
        await lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            if (ended)
            {
                return;
            }

            ended = true;
            await StopSandboxAsync();
            var status = new SessionStatus { Phase = SessionPhase.Ended, EndReason = reason };
            if (startedAt is { } at)
            {
                status.StartedAt = Timestamp.FromDateTimeOffset(at);
            }

            var message = StatusMessage(status);
            message.Actor = reason == SessionEndReason.Learner ? Actor.Learner : Actor.System;
            await Events.PublishAsync(message, CancellationToken.None);
            await Events.CloseAsync(WebSocketCloseStatus.NormalClosure, "The session has ended.");
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            ended = true;
            await StopSandboxAsync();
            await Events.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "The server is restarting.");
        }
        finally
        {
            lifecycle.Release();
        }

        Events.Dispose();
        stopping.Dispose();
        lifecycle.Dispose();
    }

    private async Task AttachSandboxAsync(CancellationToken cancellationToken)
    {
        var opened = await sandboxes.OpenAsync(sandboxId, sandboxHost, cancellationToken);
        opened.LinkChanged += OnLinkChanged;
        Volatile.Write(ref sandbox, opened);
        pump = PumpAsync(opened, stopping.Token);
    }

    private async Task StopSandboxAsync()
    {
        if (Volatile.Read(ref sandbox) is not { } current)
        {
            return;
        }

        current.LinkChanged -= OnLinkChanged;
        await stopping.CancelAsync();
        await pump;
        await current.DisposeAsync();
        Volatile.Write(ref sandbox, null);
    }

    // Turns the sandbox's state stream into session messages.
    private async Task PumpAsync(ISandboxSession source, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await foreach (var frame in source.State.WithCancellation(cancellationToken))
            {
                if (ToServerMessage(frame) is not { } message)
                {
                    continue;
                }

                try
                {
                    await Events.PublishAsync(message, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    LogPublishFailed(logger, Id, exception);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The session is stopping.
        }
        catch (Exception exception)
        {
            LogPumpFailed(logger, Id, exception);
        }
    }

    private static ServerMessage? ToServerMessage(HarnessFrame frame)
    {
        var message = new ServerMessage { Actor = Actor.System };
        switch (frame.BodyCase)
        {
            case HarnessFrame.BodyOneofCase.Snapshot:
                message.TopologySnapshot = frame.Snapshot;
                return message;
            case HarnessFrame.BodyOneofCase.Diff:
                message.TopologyDiff = frame.Diff;
                return message;
            case HarnessFrame.BodyOneofCase.ClusterEvent:
                message.ClusterEvent = frame.ClusterEvent;
                return message;
            default:
                // Nothing the lab shows yet.
                return null;
        }
    }

    private void OnLinkChanged(object? sender, LinkChangedEventArgs e)
    {
        var status = LiveStatus();
        if (e.Link == SandboxLink.Reconnecting)
        {
            status = new SessionStatus { Phase = SessionPhase.Reconnecting, ReconnectAttempt = e.ReconnectAttempt };
            if (e.LastStateAt is { } lastStateAt)
            {
                status.LastStateAt = Timestamp.FromDateTimeOffset(lastStateAt);
            }
        }

        _ = PublishLinkStatusAsync(status, stopping.Token);
    }

    private async Task PublishLinkStatusAsync(SessionStatus status, CancellationToken cancellationToken)
    {
        try
        {
            await Events.PublishAsync(StatusMessage(status), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The session is stopping.
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, Id, exception);
        }
    }

    private SessionStatus LiveStatus()
    {
        var status = new SessionStatus { Phase = SessionPhase.Live };
        if (startedAt is { } at)
        {
            status.StartedAt = Timestamp.FromDateTimeOffset(at);
        }

        return status;
    }

    private static ServerMessage StatusMessage(SessionStatus status) =>
        new() { Actor = Actor.System, SessionStatus = status };

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not send a message of session {SessionId}")]
    private static partial void LogPublishFailed(ILogger logger, Guid sessionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The sandbox stream of session {SessionId} failed")]
    private static partial void LogPumpFailed(ILogger logger, Guid sessionId, Exception exception);
}
