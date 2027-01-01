namespace KubernetesLearning.Api.Persistence;

public sealed record EventRetention(TimeSpan KeepFor);
