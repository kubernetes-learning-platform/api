using System.Threading.Channels;
using Google.Protobuf;
using KubernetesLearning.Api.Errors;
using KubernetesLearning.Api.Realtime;
using KubernetesLearning.SandboxClient;
using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Sessions;

public sealed partial class SessionTerminal(Guid sessionId, EventFanout events, ILogger logger, CancellationToken stopping)
{
    private const int ChunkCapacity = 256;
    private const string ShellId = "main";

    private static readonly Target workstation = new() { Workstation = new Workstation() };

    private ISandboxTerminal? shell;
    private Task relay = Task.CompletedTask;
    private uint cols;
    private uint rows;

    public async Task<Error?> ResizeAsync(
        ISandboxSession sandbox, uint newCols, uint newRows, CancellationToken cancellationToken)
    {
        if (shell is not { ExitCode: null } open)
        {
            return (await OpenAsync(sandbox, newCols, newRows, cancellationToken)).Error;
        }

        var error = await open.ResizeAsync(newCols, newRows, cancellationToken);
        if (error is null)
        {
            (cols, rows) = (newCols, newRows);
        }

        return error;
    }

    public async Task<Error?> WriteAsync(ISandboxSession sandbox, ByteString data, CancellationToken cancellationToken)
    {
        if (shell is { ExitCode: null } open)
        {
            return await open.WriteAsync(data, cancellationToken);
        }

        if (cols == 0)
        {
            return new Error { Code = ErrorCode.NotFound, Message = "The terminal opens with the first TerminalResize." };
        }

        var (reopened, error) = await OpenAsync(sandbox, cols, rows, cancellationToken);
        return reopened is null ? error : await reopened.WriteAsync(data, cancellationToken);
    }

    public async Task StopAsync()
    {
        await relay;
        shell = null;
    }

    private async Task<(ISandboxTerminal? Shell, Error? Error)> OpenAsync(
        ISandboxSession sandbox, uint newCols, uint newRows, CancellationToken cancellationToken)
    {
        await relay;
        var opened = await sandbox.OpenTerminalAsync(ShellId, workstation, newCols, newRows, cancellationToken);
        if (opened.Terminal is not { } started)
        {
            return (null, opened.Error);
        }

        shell = started;
        (cols, rows) = (newCols, newRows);
        relay = RelayAsync(started);
        return (started, null);
    }

    private async Task RelayAsync(ISandboxTerminal source)
    {
        await Task.Yield();
        var output = Channel.CreateBounded<ByteString>(new BoundedChannelOptions(ChunkCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var copying = CopyOutputAsync(source, output.Writer, stopping);
        var relaying = events.RelayTerminalOutputAsync(output.Reader, stopping);
        if (await Attempt.RunUntilCancelledAsync(() => Task.WhenAll(copying, relaying), stopping) is { } failure)
        {
            LogRelayFailed(logger, sessionId, failure);
        }
    }

    private static async Task CopyOutputAsync(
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

    [LoggerMessage(Level = LogLevel.Error, Message = "The terminal output of session {SessionId} failed")]
    private static partial void LogRelayFailed(ILogger logger, Guid sessionId, Exception exception);
}
