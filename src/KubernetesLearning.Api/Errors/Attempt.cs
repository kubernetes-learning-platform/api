namespace KubernetesLearning.Api.Errors;

internal static class Attempt
{
    public static Exception? Run<T>(Action work)
        where T : Exception =>
        Run(work, error => error is T);

    public static Exception? Run<T1, T2>(Action work)
        where T1 : Exception
        where T2 : Exception =>
        Run(work, error => error is T1 or T2);

    private static Exception? Run(Action work, Func<Exception, bool> expected)
    {
        try
        {
            work();
            return null;
        }
        catch (Exception failure) when (expected(failure))
        {
            return failure;
        }
    }

    public static async Task<Exception?> RunAsync(Func<Task> work, Func<Exception, bool> expected)
    {
        ArgumentNullException.ThrowIfNull(work);
        try
        {
            await work();
            return null;
        }
        catch (Exception failure) when (expected(failure))
        {
            return failure;
        }
    }

    public static Task<Exception?> RunAsync<T>(Func<Task> work)
        where T : Exception =>
        RunAsync(work, error => error is T);

    public static Task<Exception?> RunAsync<T1, T2>(Func<Task> work)
        where T1 : Exception
        where T2 : Exception =>
        RunAsync(work, error => error is T1 or T2);

    public static async Task<Exception?> RunUntilCancelledAsync(Func<Task> work, CancellationToken cancellationToken)
    {
        var failure = await RunAsync<Exception>(work);
        return failure is OperationCanceledException && cancellationToken.IsCancellationRequested ? null : failure;
    }
}
