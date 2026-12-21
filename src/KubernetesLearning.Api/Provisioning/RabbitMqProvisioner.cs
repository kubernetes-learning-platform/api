using System.Data.Common;
using Google.Protobuf;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client.Events;

namespace KubernetesLearning.Api.Provisioning;

public sealed partial class RabbitMqProvisioner(
    WorkQueueClient queue,
    IServiceScopeFactory scopes,
    SessionRegistry registry,
    SessionBoot boot,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<RabbitMqProvisioner> logger) : BackgroundService, ISandboxProvisioner
{
    private const string DeadLetterFailure = "No sandbox could be created for this session. Start a new one.";
    private const int SandboxIdLength = 128;
    private const int SandboxHostLength = 256;

    private readonly SemaphoreSlim placing = new(1, 1);

    public Task<Error?> StartAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var request = new ProvisionRequest { RequestId = sessionId.ToString(), SessionId = sessionId.ToString() };
        return queue.PublishAsync(WorkQueueClient.ProvisionQueue, request, request.RequestId, cancellationToken);
    }

    public async Task TeardownAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sandboxId = await db.Sessions.AsNoTracking()
                .Where(s => s.Id == sessionId)
                .Select(s => s.SandboxId)
                .SingleOrDefaultAsync(cancellationToken);
            if (sandboxId is not null)
            {
                _ = TeardownUntilSentAsync(Teardown(sessionId, sandboxId));
            }
        }

        await SendPlacesAsync(cancellationToken);
    }

    public override void Dispose()
    {
        placing.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await boot.ResumeAsync(TimeSpan.Zero, stoppingToken);
        await queue.ConnectAsync(
            new Dictionary<string, Func<BasicDeliverEventArgs, CancellationToken, Task<DeliveryOutcome>>>
            {
                [WorkQueueClient.ResultsQueue] = OnResultAsync,
                [WorkQueueClient.ProvisionDeadQueue] = OnProvisionDeadAsync,
                [WorkQueueClient.TeardownDeadQueue] = OnTeardownDeadAsync,
            },
            stoppingToken);
    }

    private static TeardownRequest Teardown(Guid sessionId, string sandboxId) => new()
    {
        RequestId = Guid.NewGuid().ToString(),
        SessionId = sessionId.ToString(),
        SandboxId = sandboxId,
    };

    private static T? Parse<T>(MessageParser<T> parser, ReadOnlyMemory<byte> body)
        where T : class, IMessage<T>
    {
        T? message = null;
        return Attempt.Run<InvalidProtocolBufferException>(() => message = parser.ParseFrom(body.Span)) is null ? message : null;
    }

    private static bool IsReadable(ProvisionResult result) => result.OutcomeCase switch
    {
        ProvisionResult.OutcomeOneofCase.Provisioned => result.Provisioned is
        {
            SandboxId.Length: > 0 and <= SandboxIdLength,
            Host.Length: > 0 and <= SandboxHostLength,
        },
        ProvisionResult.OutcomeOneofCase.Failed => true,
        _ => false,
    };

    private static bool IsPassing(Exception error) =>
        error is DbException or TimeoutException or InvalidOperationException { InnerException: DbException or TimeoutException };

    private Task<DeliveryOutcome> OnResultAsync(BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        if (Parse(ProvisionResult.Parser, delivery.Body) is not { } result
            || !Guid.TryParse(result.RequestId, out var sessionId)
            || !IsReadable(result))
        {
            return Task.FromResult(DeliveryOutcome.Unreadable);
        }

        return UntilPassedAsync(() => result.OutcomeCase == ProvisionResult.OutcomeOneofCase.Failed
            ? FailQueuedAsync(sessionId, result.Failed.Message, cancellationToken)
            : PlaceAsync(sessionId, result.Provisioned, cancellationToken));
    }

    private Task<DeliveryOutcome> OnProvisionDeadAsync(BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        var id = Parse(ProvisionRequest.Parser, delivery.Body) is { SessionId.Length: > 0 } request
            ? request.SessionId
            : delivery.BasicProperties.MessageId;
        if (!Guid.TryParse(id, out var sessionId))
        {
            return Task.FromResult(DeliveryOutcome.Unreadable);
        }

        LogProvisionDead(logger, sessionId);
        return UntilPassedAsync(() => FailQueuedAsync(sessionId, DeadLetterFailure, cancellationToken));
    }

    private Task<DeliveryOutcome> OnTeardownDeadAsync(BasicDeliverEventArgs delivery, CancellationToken cancellationToken)
    {
        if (Parse(TeardownRequest.Parser, delivery.Body) is not { } request)
        {
            return Task.FromResult(DeliveryOutcome.Unreadable);
        }

        LogTeardownDead(logger, request.SandboxId, request.SessionId);
        return Task.FromResult(DeliveryOutcome.Handled);
    }

    private async Task<DeliveryOutcome> UntilPassedAsync(Func<Task<bool>> work)
    {
        var done = false;
        if (await Attempt.RunAsync(async () => done = await work(), IsPassing) is { } failure)
        {
            LogHandlingFailed(logger, WorkQueueClient.RetryPause.TotalSeconds, failure);
        }

        return done ? DeliveryOutcome.Handled : DeliveryOutcome.TryAgain;
    }

    private async Task<bool> PlaceAsync(Guid sessionId, Provisioned sandbox, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var placed = await db.Sessions
            .Where(s => s.Id == sessionId && s.Status == SessionState.Queued && s.SandboxId == null)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Status, SessionState.Starting)
                    .SetProperty(s => s.SandboxId, sandbox.SandboxId)
                    .SetProperty(s => s.SandboxHost, sandbox.Host),
                cancellationToken);
        if (placed > 0)
        {
            await registry.SessionStartingAsync(sessionId, cancellationToken);
            boot.Start(sessionId, TimeSpan.Zero);
            await SendPlacesAsync(cancellationToken);
            return true;
        }

        var session = await db.Sessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.Status, s.SandboxId })
            .SingleOrDefaultAsync(cancellationToken);
        if (session is not null && SessionStatuses.IsActive(session.Status) && session.SandboxId == sandbox.SandboxId)
        {
            return true;
        }

        LogUnwantedSandbox(logger, sandbox.SandboxId, sessionId);
        var teardown = Teardown(sessionId, sandbox.SandboxId);
        return await queue.PublishAsync(WorkQueueClient.TeardownQueue, teardown, teardown.RequestId, cancellationToken) is null;
    }

    private async Task<bool> FailQueuedAsync(Guid sessionId, string? message, CancellationToken cancellationToken)
    {
        var text = SessionStatuses.FailureText(message);
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = time.GetUtcNow();
            var failed = await db.Sessions
                .Where(s => s.Id == sessionId && s.Status == SessionState.Queued)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(s => s.Status, SessionState.Failed)
                        .SetProperty(s => s.FailureMessage, text)
                        .SetProperty(s => s.EndedAt, now),
                    cancellationToken);
            if (failed == 0)
            {
                return true;
            }
        }

        LogSessionFailed(logger, sessionId, text);
        await registry.SessionFailedAsync(sessionId, SessionStatuses.Failure(text));
        await SendPlacesAsync(cancellationToken);
        return true;
    }

    private async Task SendPlacesAsync(CancellationToken cancellationToken)
    {
        await placing.WaitAsync(cancellationToken);
        try
        {
            await registry.SendQueuePositionsAsync(cancellationToken);
        }
        finally
        {
            placing.Release();
        }
    }

    private async Task TeardownUntilSentAsync(TeardownRequest request)
    {
        var stopping = lifetime.ApplicationStopping;
        var sent = false;
        var failure = await Attempt.RunUntilCancelledAsync(
            async () =>
            {
                while (!(sent = await queue.PublishAsync(WorkQueueClient.TeardownQueue, request, request.RequestId, stopping) is null))
                {
                    await Task.Delay(WorkQueueClient.RetryPause, time, stopping);
                }
            },
            stopping);
        if (!sent)
        {
            LogTeardownNotSent(logger, request.SandboxId, request.SessionId, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not handle a work queue message; trying again in {Seconds} s")]
    private static partial void LogHandlingFailed(ILogger logger, double seconds, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Session {SessionId} failed: {Reason}")]
    private static partial void LogSessionFailed(ILogger logger, Guid sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tearing down sandbox {SandboxId}, which session {SessionId} no longer needs")]
    private static partial void LogUnwantedSandbox(ILogger logger, string sandboxId, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "RabbitMQ gave up on the start of session {SessionId}")]
    private static partial void LogProvisionDead(ILogger logger, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "RabbitMQ gave up on tearing down sandbox {SandboxId} of session {SessionId}; envmgr's lifetime limit removes it")]
    private static partial void LogTeardownDead(ILogger logger, string sandboxId, string sessionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The teardown of sandbox {SandboxId} of session {SessionId} wasn't sent; envmgr's lifetime limit removes it")]
    private static partial void LogTeardownNotSent(ILogger logger, string sandboxId, string sessionId, Exception? exception);
}
