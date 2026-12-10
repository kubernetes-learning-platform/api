using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed class TopologyCache(ulong? snapshotSeq)
{
    public ulong? SnapshotSeq { get; private set; } = snapshotSeq;

    public void Observe(ServerMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.BodyCase == ServerMessage.BodyOneofCase.TopologySnapshot)
        {
            SnapshotSeq = message.Seq;
        }
    }
}
