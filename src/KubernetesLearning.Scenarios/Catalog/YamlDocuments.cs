using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KubernetesLearning.Scenarios.Catalog;

internal static class YamlDocuments
{
    public static IReadOnlyList<YamlNode> Parse(string file, string text)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(text));
        }
        catch (YamlException problem)
        {
            throw new ScenarioException($"{file}: line {problem.Start.Line} isn't valid YAML. {problem.Message}", problem);
        }
        catch (InvalidOperationException problem)
        {
            throw new ScenarioException($"{file} isn't valid YAML. A [ or {{ may not be closed.", problem);
        }

        return [.. stream.Documents.Select(document => document.RootNode)];
    }
}
