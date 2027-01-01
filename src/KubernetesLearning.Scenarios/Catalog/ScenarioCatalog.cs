namespace KubernetesLearning.Scenarios.Catalog;

public sealed class ScenarioCatalog
{
    private readonly Dictionary<string, ScenarioDefinition> byId;

    private ScenarioCatalog(IEnumerable<ScenarioDefinition> scenarios)
    {
        Scenarios = [.. scenarios.OrderBy(scenario => scenario.Level).ThenBy(scenario => scenario.Title, StringComparer.Ordinal)];
        byId = Scenarios.ToDictionary(scenario => scenario.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<ScenarioDefinition> Scenarios { get; }

    public ScenarioDefinition? Find(string id) => byId.GetValueOrDefault(id);

    public static ScenarioCatalog Load(string root)
    {
        var folders = Directory.Exists(root) ? Directory.EnumerateDirectories(root).Where(HasFiles) : [];
        var catalog = new ScenarioCatalog(folders.Select(ScenarioReader.Read));
        foreach (var scenario in catalog.Scenarios)
        {
            foreach (var prerequisite in scenario.Prerequisites)
            {
                if (prerequisite == scenario.Id || catalog.Find(prerequisite) is null)
                {
                    throw new ScenarioException(
                        $"{ScenarioReader.FileOf(scenario.Id)}: prerequisites has '{prerequisite}', which isn't another scenario.");
                }
            }
        }

        return catalog;
    }

    private static bool HasFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();
}
