using System.Collections.Concurrent;

namespace KubernetesLearning.Api.Sessions;

public sealed class SessionActivity(TimeProvider time)
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> inputs = new();

    public void InputReceived(Guid sessionId) => inputs[sessionId] = time.GetUtcNow();

    public IReadOnlyList<KeyValuePair<Guid, DateTimeOffset>> TakeInputs()
    {
        var taken = inputs.ToArray();
        foreach (var input in taken)
        {
            inputs.TryRemove(input);
        }

        return taken;
    }
}
