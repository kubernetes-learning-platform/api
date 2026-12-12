using KubernetesLearning.V1;

namespace KubernetesLearning.Api.Realtime;

public sealed record Subscription(ulong LastSeq, ulong? SnapshotSeq, SessionStatus Status);
