using KubernetesLearning.V1;

namespace KubernetesLearning.Scenarios.Catalog;

public sealed record ScenarioStep(
    string Id,
    string Goal,
    bool Optional,
    string StartManifests,
    string? EnterManifests,
    string SolutionManifests,
    IReadOnlyList<CheckSpec> Checks,
    IReadOnlyList<string> Hints,
    string? HelperNotes);
