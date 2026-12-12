namespace KubernetesLearning.Api.Persistence.Entities;

public enum SessionState
{
    Queued,
    Starting,
    Live,
    Reconnecting,
    Ended,
    Failed,
}
