using KubernetesLearning.V1;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Sessions;

public sealed record SessionStart(SessionEntity? Session, Error? Refusal);
