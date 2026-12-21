namespace KubernetesLearning.Api.Sessions;

public sealed record SessionLimits(TimeSpan IdleTime, TimeSpan MaxLifetime);
