using Google.Protobuf;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.V1;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace KubernetesLearning.Api.Provisioning;

public sealed partial class WorkQueueClient(WorkQueueSettings settings, TimeProvider time, ILogger<WorkQueueClient> logger) : IAsyncDisposable
{
    public const string ProvisionQueue = "sandbox.provision";
    public const string TeardownQueue = "sandbox.teardown";
    public const string ResultsQueue = "sandbox.results";
    public const string ProvisionDeadQueue = "sandbox.provision.dead";
    public const string TeardownDeadQueue = "sandbox.teardown.dead";

    public static readonly TimeSpan RetryPause = TimeSpan.FromSeconds(5);

    private const string ContentType = "application/x-protobuf";
    private const int DeliveryLimit = 3;
    private const ushort Prefetch = 8;
    private static readonly TimeSpan confirmTimeout = TimeSpan.FromSeconds(10);

    private static readonly Error unreachable = new()
    {
        Code = ErrorCode.Unavailable,
        Message = "Sessions can't start right now. Try again in a moment.",
        Retryable = true,
    };

    private readonly SemaphoreSlim publishing = new(1, 1);
    private readonly List<IChannel> consumers = [];
    private IConnection? connection;
    private IChannel? publisher;
    private CancellationToken stopping;

    public async Task ConnectAsync(
        IReadOnlyDictionary<string, Func<BasicDeliverEventArgs, CancellationToken, Task<DeliveryOutcome>>> handlers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        stopping = cancellationToken;
        while (true)
        {
            if (await Attempt.RunAsync(() => OpenAsync(handlers, cancellationToken), IsBrokerFailure) is not { } failure)
            {
                LogConnected(logger);
                return;
            }

            LogConnectFailed(logger, RetryPause.TotalSeconds, failure);
            await Task.Delay(RetryPause, time, cancellationToken);
        }
    }

    public async Task<Error?> PublishAsync(string queue, IMessage message, string requestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Volatile.Read(ref publisher) is not { IsOpen: true } channel)
        {
            return unreachable;
        }

        var properties = new BasicProperties
        {
            MessageId = requestId,
            Type = message.Descriptor.FullName,
            ContentType = ContentType,
            Persistent = true,
        };
        using var timeout = new CancellationTokenSource(confirmTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var failure = await Attempt.RunAsync(
            async () =>
            {
                await publishing.WaitAsync(linked.Token);
                try
                {
                    await channel.BasicPublishAsync(string.Empty, queue, mandatory: true, properties, message.ToByteArray(), linked.Token);
                }
                finally
                {
                    publishing.Release();
                }
            },
            error => IsBrokerFailure(error) || (error is OperationCanceledException && !cancellationToken.IsCancellationRequested));
        if (failure is null)
        {
            return null;
        }

        LogPublishFailed(logger, queue, requestId, failure);
        return unreachable;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var channel in consumers)
        {
            await channel.DisposeAsync();
        }

        if (publisher is { } open)
        {
            await open.DisposeAsync();
        }

        if (connection is { } current)
        {
            await current.DisposeAsync();
        }

        publishing.Dispose();
    }

    private static bool IsBrokerFailure(Exception error) => error is RabbitMQClientException or IOException;

    private static Dictionary<string, object?> QuorumArguments() => new() { ["x-queue-type"] = "quorum" };

    private static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        foreach (var queue in new[] { ProvisionQueue, TeardownQueue })
        {
            var arguments = QuorumArguments();
            arguments["x-delivery-limit"] = DeliveryLimit;
            arguments["x-dead-letter-exchange"] = string.Empty;
            arguments["x-dead-letter-routing-key"] = $"{queue}.dead";
            await channel.QueueDeclareAsync(
                queue, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: cancellationToken);
        }

        foreach (var queue in new[] { ResultsQueue, ProvisionDeadQueue, TeardownDeadQueue })
        {
            await channel.QueueDeclareAsync(
                queue, durable: true, exclusive: false, autoDelete: false, QuorumArguments(), cancellationToken: cancellationToken);
        }
    }

    private async Task OpenAsync(
        IReadOnlyDictionary<string, Func<BasicDeliverEventArgs, CancellationToken, Task<DeliveryOutcome>>> handlers,
        CancellationToken cancellationToken)
    {
        var factory = new ConnectionFactory
        {
            Uri = settings.Url,
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
            NetworkRecoveryInterval = RetryPause,
        };
        var opened = await factory.CreateConnectionAsync("kubelab-api", cancellationToken);
        IChannel? publishingChannel = null;
        var consuming = new List<IChannel>();
        try
        {
            publishingChannel = await opened.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                cancellationToken);
            await DeclareAsync(publishingChannel, cancellationToken);
            foreach (var (queue, handle) in handlers)
            {
                var channel = await opened.CreateChannelAsync(cancellationToken: cancellationToken);
                consuming.Add(channel);
                await channel.BasicQosAsync(0, Prefetch, global: false, cancellationToken);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += (_, delivery) => DeliverAsync(channel, queue, delivery, handle);
                await channel.BasicConsumeAsync(queue, autoAck: false, consumer, cancellationToken);
            }
        }
        catch
        {
            foreach (var channel in consuming)
            {
                await channel.DisposeAsync();
            }

            if (publishingChannel is not null)
            {
                await publishingChannel.DisposeAsync();
            }

            await opened.DisposeAsync();
            throw;
        }

        connection = opened;
        consumers.AddRange(consuming);
        Volatile.Write(ref publisher, publishingChannel);
    }

    private async Task DeliverAsync(
        IChannel channel,
        string queue,
        BasicDeliverEventArgs delivery,
        Func<BasicDeliverEventArgs, CancellationToken, Task<DeliveryOutcome>> handle)
    {
        while (channel.IsOpen && !stopping.IsCancellationRequested)
        {
            var outcome = DeliveryOutcome.TryAgain;
            if (await Attempt.RunAsync(
                async () => outcome = await handle(delivery, stopping),
                error => error is OperationCanceledException && stopping.IsCancellationRequested) is not null)
            {
                return;
            }

            switch (outcome)
            {
                case DeliveryOutcome.Handled:
                    await SettleAsync(() => channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stopping).AsTask());
                    return;
                case DeliveryOutcome.Unreadable:
                    LogUnreadable(logger, queue, delivery.BasicProperties.MessageId);
                    await SettleAsync(() => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, stopping).AsTask());
                    return;
                default:
                    await Attempt.RunUntilCancelledAsync(() => Task.Delay(RetryPause, time, stopping), stopping);
                    break;
            }
        }
    }

    private async Task SettleAsync(Func<Task> settle)
    {
        if (await Attempt.RunAsync(settle, error => IsBrokerFailure(error) || error is OperationCanceledException) is { } failure)
        {
            LogSettleFailed(logger, failure);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to the work queue")]
    private static partial void LogConnected(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not connect to the work queue; trying again in {Seconds} s")]
    private static partial void LogConnectFailed(ILogger logger, double seconds, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not publish {RequestId} to {Queue}")]
    private static partial void LogPublishFailed(ILogger logger, string queue, string requestId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dropped an unreadable message {MessageId} from {Queue}")]
    private static partial void LogUnreadable(ILogger logger, string queue, string? messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not ack or reject a message; RabbitMQ delivers it again")]
    private static partial void LogSettleFailed(ILogger logger, Exception exception);
}
