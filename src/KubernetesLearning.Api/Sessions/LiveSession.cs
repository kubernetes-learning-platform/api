using System.Net.WebSockets;
using System.Threading.Channels;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Realtime;
using KubernetesLearning.SandboxClient;
using KubernetesLearning.V1;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

public sealed partial class LiveSession : IAsyncDisposable
{
    public static readonly TimeSpan BootLimit = TimeSpan.FromMinutes(10);

    private const int TerminalChunkCapacity = 256;
    private const string SandboxGone = "Your cluster is gone, so this session can't go on. Start a new session.";
    private const string BootTooLong = "Your cluster didn't start in time. Start a new session.";

    private readonly ISandboxSessionFactory sandboxes;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private string sandboxId;
    private string? sandboxHost;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly CancellationTokenSource stopping = new();
    private readonly TaskCompletionSource<bool> booted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string?> lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ISandboxSession? sandbox;
    private Task pump = Task.CompletedTask;
    private ISandboxTerminal? terminal;
    private Task terminalRelay = Task.CompletedTask;
    private uint terminalCols;
    private uint terminalRows;
    private DateTimeOffset? startedAt;
    private SessionPhase phase;
    private uint? queuePosition;
    private StartingStep startingStep;
    private bool clusterReady;
    private bool ended;

    private LiveSession(
        SessionEntity session,
        SessionStatus status,
        EventFanout events,
        ISandboxSessionFactory sandboxes,
        TimeProvider time,
        ILogger logger)
    {
        Id = session.Id;
        Events = events;
        this.sandboxes = sandboxes;
        this.time = time;
        this.logger = logger;
        (sandboxId, sandboxHost) = SandboxOf(session);
        startedAt = session.StartedAt;
        phase = status.Phase is SessionPhase.Queued or SessionPhase.Starting ? status.Phase : SessionPhase.Live;
        queuePosition = status.HasQueuePosition ? status.QueuePosition : null;
        startingStep = status.StartingStep;
        if (phase == SessionPhase.Live)
        {
            booted.TrySetResult(true);
        }
    }

    public Guid Id { get; }

    public EventFanout Events { get; }

    public Task<string?> Lost => lost.Task;

    public static async Task<LiveSession> OpenAsync(
        SessionEntity session,
        uint? queuePosition,
        ISandboxSessionFactory sandboxes,
        EventStore store,
        TimeProvider time,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var status = SessionStatuses.From(session, queuePosition);
        var events = await EventFanout.OpenAsync(session.Id, status, store, time, logger, cancellationToken);
        var live = new LiveSession(session, status, events, sandboxes, time, logger);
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

    public async Task QueuedAsync(uint position, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (ended || phase != SessionPhase.Queued || queuePosition == position)
            {
                return;
            }

            if (await TryPublishAsync(StatusMessage(SessionStatuses.Queued(position)), cancellationToken))
            {
                queuePosition = position;
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (ended || phase != SessionPhase.Queued)
            {
                return;
            }

            phase = SessionPhase.Starting;
            await PublishStepAsync(StartingStep.WaitingForSandbox, cancellationToken);
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task<bool> BootAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (ended)
            {
                return false;
            }

            if (sandbox is null)
            {
                (sandboxId, sandboxHost) = SandboxOf(session);
                phase = SessionPhase.Starting;
                await PublishStepAsync(StartingStep.Connecting, cancellationToken);
                if (await Attempt.RunAsync<ArgumentException>(() => AttachSandboxAsync(cancellationToken)) is { } refused)
                {
                    LogSandboxRefused(logger, Id, refused);
                    Lose(SessionStatuses.DefaultFailure);
                }
            }
        }
        finally
        {
            lifecycle.Release();
        }

        var ready = booted.Task.WaitAsync(BootLimit, time, cancellationToken);
        if (await Attempt.RunAsync<TimeoutException>(() => ready) is null)
        {
            return await ready;
        }

        Lose(BootTooLong);
        return false;
    }

    public async Task GoLiveAsync(DateTimeOffset at, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (ended || phase == SessionPhase.Live)
            {
                return;
            }

            phase = SessionPhase.Live;
            booted.TrySetResult(true);
            startedAt = at;
            await Events.PublishAsync(StatusMessage(LiveStatus()), cancellationToken);
            if (sandbox is null)
            {
                await AttachSandboxAsync(cancellationToken);
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task<Error?> ResizeTerminalAsync(uint cols, uint rows, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (TerminalRefusal() is { } refusal)
            {
                return refusal;
            }

            if (terminal is not { ExitCode: null } open)
            {
                return await OpenTerminalAsync(cols, rows, cancellationToken);
            }

            var error = await open.ResizeAsync(cols, rows, cancellationToken);
            if (error is null)
            {
                (terminalCols, terminalRows) = (cols, rows);
            }

            return error;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public async Task<Error?> WriteTerminalAsync(ByteString data, CancellationToken cancellationToken)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (TerminalRefusal() is { } refusal)
            {
                return refusal;
            }

            if (terminal is { ExitCode: null } open)
            {
                return await open.WriteAsync(data, cancellationToken);
            }

            if (terminalCols == 0)
            {
                return new Error { Code = ErrorCode.NotFound, Message = "The terminal opens with the first TerminalResize." };
            }

            if (await OpenTerminalAsync(terminalCols, terminalRows, cancellationToken) is { } openError)
            {
                return openError;
            }

            return terminal is { } reopened ? await reopened.WriteAsync(data, cancellationToken) : null;
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public Task EndAsync(SessionEndReason reason) => FinishAsync(
        new SessionStatus { Phase = SessionPhase.Ended, EndReason = reason },
        reason == SessionEndReason.Learner ? Actor.Learner : Actor.System,
        "The session has ended.");

    public Task FailAsync(Error failure) => FinishAsync(
        new SessionStatus { Phase = SessionPhase.Failed, Failure = failure }, Actor.System, "The session has failed.");

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            ended = true;
            booted.TrySetResult(false);
            lost.TrySetResult(null);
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

    private static (string Id, string? Host) SandboxOf(SessionEntity session) =>
        (session.SandboxId ?? $"fake-{session.Id:N}", session.SandboxHost);

    private async Task FinishAsync(SessionStatus status, Actor actor, string closeReason)
    {
        await lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            if (ended)
            {
                return;
            }

            ended = true;
            booted.TrySetResult(false);
            lost.TrySetResult(null);
            await StopSandboxAsync();
            if (startedAt is { } at)
            {
                status.StartedAt = Timestamp.FromDateTimeOffset(at);
            }

            var message = StatusMessage(status);
            message.Actor = actor;
            try
            {
                await Events.PublishAsync(message, CancellationToken.None);
            }
            finally
            {
                await Events.CloseAsync(WebSocketCloseStatus.NormalClosure, closeReason);
            }
        }
        finally
        {
            lifecycle.Release();
        }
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
        await terminalRelay;
        terminal = null;
        await current.DisposeAsync();
        Volatile.Write(ref sandbox, null);
    }

    private Error? TerminalRefusal() => Volatile.Read(ref sandbox) switch
    {
        null => Unavailable("The terminal opens when the session is live."),
        _ when phase != SessionPhase.Live => Unavailable("The terminal opens when the session is live."),
        { Link: SandboxLink.Reconnecting } => Unavailable("The link to the sandbox is reconnecting."),
        _ => null,
    };

    private async Task<Error?> OpenTerminalAsync(uint cols, uint rows, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref sandbox) is not { } current)
        {
            return Unavailable("The terminal opens when the session is live.");
        }

        await terminalRelay;
        var opened = await current.OpenTerminalAsync(cols, rows, cancellationToken);
        if (opened.Terminal is not { } started)
        {
            return opened.Error;
        }

        terminal = started;
        (terminalCols, terminalRows) = (cols, rows);
        terminalRelay = RelayTerminalAsync(started, stopping.Token);
        return null;
    }

    private async Task RelayTerminalAsync(ISandboxTerminal source, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var output = Channel.CreateBounded<ByteString>(new BoundedChannelOptions(TerminalChunkCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var copying = CopyTerminalOutputAsync(source, output.Writer, cancellationToken);
        var relaying = Events.RelayTerminalOutputAsync(output.Reader, cancellationToken);
        if (await Attempt.RunUntilCancelledAsync(() => Task.WhenAll(copying, relaying), cancellationToken) is { } failure)
        {
            LogTerminalFailed(logger, Id, failure);
        }
    }

    private static async Task CopyTerminalOutputAsync(
        ISandboxTerminal source, ChannelWriter<ByteString> output, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var chunk in source.Output.WithCancellation(cancellationToken))
            {
                await output.WriteAsync(chunk, cancellationToken);
            }
        }
        finally
        {
            output.TryComplete();
        }
    }

    private static Error Unavailable(string message) =>
        new() { Code = ErrorCode.Unavailable, Message = message, Retryable = true };

    private async Task PumpAsync(ISandboxSession source, CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (await Attempt.RunUntilCancelledAsync(() => ForwardAllAsync(source, cancellationToken), cancellationToken) is { } failure)
        {
            LogPumpFailed(logger, Id, failure);
            return;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            Lose(SandboxGone);
        }
    }

    private void Lose(string failure)
    {
        booted.TrySetResult(false);
        lost.TrySetResult(failure);
    }

    private async Task ForwardAllAsync(ISandboxSession source, CancellationToken cancellationToken)
    {
        var missed = false;
        await foreach (var frame in source.State.WithCancellation(cancellationToken))
        {
            if (ToServerMessage(frame) is not { } message)
            {
                continue;
            }

            var failure = await Attempt.RunAsync(
                async () =>
                {
                    await Events.PublishAsync(message, cancellationToken);
                    if (missed && message.BodyCase != ServerMessage.BodyOneofCase.TopologySnapshot)
                    {
                        await source.RequestSnapshotAsync(cancellationToken);
                    }
                },
                error => error is not OperationCanceledException);
            missed = failure is not null;
            if (failure is not null)
            {
                LogPublishFailed(logger, Id, failure);
            }
            else if (clusterReady && message.BodyCase == ServerMessage.BodyOneofCase.TopologySnapshot)
            {
                booted.TrySetResult(true);
            }
        }
    }

    private async Task PublishStepAsync(StartingStep step, CancellationToken cancellationToken)
    {
        if (await TryPublishAsync(StatusMessage(SessionStatuses.Starting(step)), cancellationToken))
        {
            startingStep = step;
        }
    }

    private async Task<bool> TryPublishAsync(ServerMessage message, CancellationToken cancellationToken)
    {
        if (await Attempt.RunAsync(
            () => Events.PublishAsync(message, cancellationToken), error => error is not OperationCanceledException) is not { } failure)
        {
            return true;
        }

        LogPublishFailed(logger, Id, failure);
        return false;
    }

    private ServerMessage? ToServerMessage(HarnessFrame frame)
    {
        var message = new ServerMessage { Actor = Actor.System };
        switch (frame.BodyCase)
        {
            case HarnessFrame.BodyOneofCase.ClusterStatus:
                return StartingMessage(frame.ClusterStatus);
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
                return null;
        }
    }

    private ServerMessage? StartingMessage(ClusterStatus cluster)
    {
        if (booted.Task.IsCompleted)
        {
            return null;
        }

        if (cluster.Phase == ClusterPhase.Ready)
        {
            clusterReady = true;
            return null;
        }

        if (cluster.Phase == ClusterPhase.Failed)
        {
            Lose(cluster.Message);
            return null;
        }

        if (SessionStatuses.StepOf(cluster.Phase) is not { } step || step == startingStep)
        {
            return null;
        }

        startingStep = step;
        return StatusMessage(SessionStatuses.Starting(step));
    }

    private void OnLinkChanged(object? sender, LinkChangedEventArgs e)
    {
        if (!booted.Task.IsCompleted)
        {
            return;
        }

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
        if (await Attempt.RunUntilCancelledAsync(
            () => Events.PublishAsync(StatusMessage(status), cancellationToken), cancellationToken) is { } failure)
        {
            LogPublishFailed(logger, Id, failure);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The terminal output of session {SessionId} failed")]
    private static partial void LogTerminalFailed(ILogger logger, Guid sessionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sandbox address of session {SessionId} can't be dialed")]
    private static partial void LogSandboxRefused(ILogger logger, Guid sessionId, Exception exception);
}
