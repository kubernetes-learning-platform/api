using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KubernetesLearning.Scenarios.Catalog;

internal sealed class YamlFields
{
    private readonly string file;
    private readonly string path;
    private readonly YamlMappingNode node;

    private YamlFields(string file, string path, YamlMappingNode node)
    {
        this.file = file;
        this.path = path;
        this.node = node;
    }

    public static YamlFields Parse(string file, string text) =>
        YamlDocuments.Parse(file, text) is [YamlMappingNode root]
            ? new YamlFields(file, "", root)
            : throw new ScenarioException($"{file} must be one YAML document with fields.");

    public void Allow(params string[] names)
    {
        foreach (var key in node.Children.Keys)
        {
            if (key is not YamlScalarNode { Value: { } name } || !names.Contains(name))
            {
                throw Problem(PathOf(key.ToString()), "isn't a known field", key);
            }
        }
    }

    public string Text(string name) => OptionalText(name) ?? throw Wrong(name, "is missing");

    public string? OptionalText(string name) => Find(name) is { } value ? TextOf(PathOf(name), value) : null;

    public IReadOnlyList<string> Texts(string name) =>
        [.. Items(name).Select((item, index) => TextOf($"{PathOf(name)}[{index}]", item))];

    public bool Flag(string name) => OptionalText(name) switch
    {
        null or "false" => false,
        "true" => true,
        _ => throw Wrong(name, "must be true or false"),
    };

    public int? OptionalNumber(string name)
    {
        if (OptionalText(name) is not { } text)
        {
            return null;
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw Wrong(name, "must be a whole number");
    }

    public YamlFields? OptionalFields(string name) => Find(name) is { } value ? FieldsOf(PathOf(name), value) : null;

    public IReadOnlyList<YamlFields> FieldsList(string name) =>
        [.. Items(name).Select((item, index) => FieldsOf($"{PathOf(name)}[{index}]", item))];

    public IReadOnlyList<YamlNode> Items(string name) => Find(name) switch
    {
        null => [],
        YamlSequenceNode list => [.. list.Children],
        _ => throw Wrong(name, "must be a list"),
    };

    public ScenarioException Wrong(string name, string problem) => Problem(PathOf(name), problem, Find(name) ?? node);

    public ScenarioException Wrong(string problem) => Problem(path, problem, node);

    private YamlNode? Find(string name)
    {
        var value = node.Children.FirstOrDefault(field => field.Key is YamlScalarNode key && key.Value == name).Value;
        return value is YamlScalarNode { Style: ScalarStyle.Plain, Value: null or "" or "~" or "null" } ? null : value;
    }

    private string TextOf(string at, YamlNode value) =>
        value is YamlScalarNode { Value: { } text } && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : throw Problem(at, "must be text", value);

    private YamlFields FieldsOf(string at, YamlNode value) =>
        value is YamlMappingNode fields ? new YamlFields(file, at, fields) : throw Problem(at, "must have fields", value);

    private string PathOf(string name) => path.Length == 0 ? name : $"{path}.{name}";

    private ScenarioException Problem(string at, string problem, YamlNode where) =>
        new($"{file}: {at} {problem} (line {where.Start.Line}).");
}
