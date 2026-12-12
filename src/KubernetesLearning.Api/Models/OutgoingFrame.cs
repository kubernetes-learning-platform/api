namespace KubernetesLearning.Api.Realtime;

public readonly record struct OutgoingFrame(ulong Seq, ReadOnlyMemory<byte> Bytes, ulong? ResyncAfter = null);
