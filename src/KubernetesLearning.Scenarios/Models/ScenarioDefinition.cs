using KubernetesLearning.V1;

namespace KubernetesLearning.Scenarios.Catalog;

public sealed record ScenarioDefinition(
    string Id,
    string Title,
    string Summary,
    ScenarioLevel Level,
    IReadOnlyList<string> Prerequisites,
    IReadOnlyList<string> Namespaces,
    IReadOnlyList<string> Images,
    IReadOnlyList<ScenarioStep> Steps);
