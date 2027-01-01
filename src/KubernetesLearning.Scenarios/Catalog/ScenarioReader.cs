using System.Text.RegularExpressions;
using KubernetesLearning.V1;

namespace KubernetesLearning.Scenarios.Catalog;

internal static partial class ScenarioReader
{
    public static string FileOf(string id) => $"{id}/scenario.yaml";

    public static ScenarioDefinition Read(string folder)
    {
        var folderName = Path.GetFileName(folder);
        var file = FileOf(folderName);
        var path = Path.Combine(folder, "scenario.yaml");
        if (!File.Exists(path))
        {
            throw new ScenarioException($"{file} is missing.");
        }

        var scenario = YamlFields.Parse(file, File.ReadAllText(path));
        scenario.Allow("id", "title", "summary", "level", "prerequisites", "namespaces", "images", "steps");

        var id = ReadId(scenario);
        if (id != folderName)
        {
            throw scenario.Wrong("id", $"must be the folder's name, '{folderName}'");
        }

        return new ScenarioDefinition(
            id,
            scenario.Text("title"),
            scenario.Text("summary"),
            ReadLevel(scenario),
            scenario.Texts("prerequisites"),
            ReadNamespaces(scenario),
            scenario.Texts("images"),
            ReadSteps(folder, scenario));
    }

    private static string ReadId(YamlFields fields)
    {
        var id = fields.Text("id");
        return IdPattern().IsMatch(id)
            ? id
            : throw fields.Wrong("id", "must be lowercase words and numbers joined by hyphens, 63 characters at most");
    }

    private static ScenarioLevel ReadLevel(YamlFields scenario) => scenario.Text("level") switch
    {
        "beginner" => ScenarioLevel.Beginner,
        "intermediate" => ScenarioLevel.Intermediate,
        "advanced" => ScenarioLevel.Advanced,
        _ => throw scenario.Wrong("level", "must be beginner, intermediate or advanced"),
    };

    private static IReadOnlyList<string> ReadNamespaces(YamlFields scenario)
    {
        var namespaces = scenario.Texts("namespaces");
        if (namespaces.Count == 0)
        {
            throw scenario.Wrong("namespaces", "needs at least one namespace");
        }

        foreach (var name in namespaces)
        {
            if (!IdPattern().IsMatch(name))
            {
                throw scenario.Wrong("namespaces", $"has '{name}', which isn't a valid name");
            }

            if (name == "default" || name.StartsWith("kube-", StringComparison.Ordinal))
            {
                throw scenario.Wrong("namespaces", $"has '{name}', which a reset can't delete");
            }
        }

        return namespaces;
    }

    private static List<ScenarioStep> ReadSteps(string folder, YamlFields scenario)
    {
        var steps = new List<ScenarioStep>();
        foreach (var fields in scenario.FieldsList("steps"))
        {
            var step = ReadStep(folder, fields);
            if (steps.Exists(earlier => earlier.Id == step.Id))
            {
                throw fields.Wrong("id", $"repeats '{step.Id}', the id of an earlier step");
            }

            steps.Add(step);
        }

        return steps.Count > 0 ? steps : throw scenario.Wrong("steps", "needs at least one step");
    }

    private static ScenarioStep ReadStep(string folder, YamlFields step)
    {
        step.Allow("id", "goal", "optional", "start", "enter", "faults", "checks", "hints", "helper", "solution");
        if (step.Items("faults").Count > 0)
        {
            throw step.Wrong("faults", "can't be used yet, only an empty list");
        }

        var id = ReadId(step);
        return new ScenarioStep(
            id,
            step.Text("goal"),
            step.Flag("optional"),
            ReadManifests(folder, step, "start") ?? throw step.Wrong("start", "is missing"),
            ReadManifests(folder, step, "enter"),
            ReadManifests(folder, step, "solution") ?? throw step.Wrong("solution", "is missing"),
            ReadChecks(id, step),
            step.Texts("hints"),
            step.OptionalText("helper"));
    }

    private static string? ReadManifests(string folder, YamlFields step, string name)
    {
        if (step.OptionalText(name) is not { } manifests)
        {
            return null;
        }

        var directory = Path.Combine(folder, manifests);
        var files = Directory.Exists(directory)
            ? Directory.GetFiles(directory).Where(file => Path.GetExtension(file) is ".yaml" or ".yml").Order(StringComparer.Ordinal).ToArray()
            : [];
        if (files.Length == 0)
        {
            throw step.Wrong(name, $"has no .yaml files in '{manifests}'");
        }

        return string.Join("\n---\n", files.Select(file => ReadManifest(folder, file)));
    }

    private static string ReadManifest(string folder, string file)
    {
        var text = File.ReadAllText(file);
        YamlDocuments.Parse(Path.GetRelativePath(Path.GetDirectoryName(folder) ?? folder, file).Replace('\\', '/'), text);
        return text.TrimEnd();
    }

    private static CheckSpec[] ReadChecks(string stepId, YamlFields step)
    {
        var checks = step.FieldsList("checks").Select((check, index) => ReadCheck($"{stepId}-{index + 1}", check)).ToArray();
        return checks.Length > 0 ? checks : throw step.Wrong("checks", "needs at least one check");
    }

    private static CheckSpec ReadCheck(string id, YamlFields check)
    {
        check.Allow("title", "subject", "resource", "http", "command");
        var spec = new CheckSpec { Id = id, Title = check.Text("title") };
        if (check.OptionalFields("subject") is { } subject)
        {
            subject.Allow("kind", "namespace", "name");
            spec.Subject = ReadResourceRef(subject);
        }

        switch (check.OptionalFields("resource"), check.OptionalFields("http"), check.OptionalFields("command"))
        {
            case ({ } resource, null, null):
                spec.Resource = ReadResourceCheck(resource);
                break;
            case (null, { } http, null):
                spec.Http = ReadHttpCheck(http);
                break;
            case (null, null, { } command):
                spec.Command = ReadCommandCheck(command);
                break;
            default:
                throw check.Wrong("must have one of resource, http or command");
        }

        return spec;
    }

    private static ResourceRef ReadResourceRef(YamlFields resource) => new()
    {
        Kind = resource.Text("kind"),
        Namespace = resource.OptionalText("namespace") ?? "",
        Name = resource.Text("name"),
    };

    private static ResourceCheck ReadResourceCheck(YamlFields resource)
    {
        resource.Allow("kind", "namespace", "name", "jsonPath", "equals");
        var check = new ResourceCheck { Resource = ReadResourceRef(resource) };
        switch (resource.OptionalText("jsonPath"), resource.OptionalText("equals"))
        {
            case (null, null):
                return check;
            case ({ } jsonPath, { } expected):
                check.JsonPath = jsonPath;
                check.Equals_ = expected;
                return check;
            default:
                throw resource.Wrong("must have both jsonPath and equals, or neither");
        }
    }

    private static HttpCheck ReadHttpCheck(YamlFields http)
    {
        http.Allow("url", "host", "status");
        var url = http.Text("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
        {
            throw http.Wrong("url", "must be a full address, such as http://cp/");
        }

        return new HttpCheck
        {
            Url = url,
            Host = http.OptionalText("host") ?? "",
            ExpectedStatus = http.OptionalNumber("status") is { } status and >= 100 and <= 599
                ? (uint)status
                : throw http.Wrong("status", "must be an HTTP status, such as 200"),
        };
    }

    private static CommandCheck ReadCommandCheck(YamlFields command)
    {
        command.Allow("node", "argv", "exit");
        var check = new CommandCheck
        {
            Target = command.OptionalText("node") is { } node ? new Target { Node = node } : new Target { Workstation = new Workstation() },
            ExpectedExit = command.OptionalNumber("exit") ?? 0,
        };
        check.Argv.AddRange(command.Texts("argv"));
        return check.Argv.Count > 0 ? check : throw command.Wrong("argv", "needs a program to run");
    }

    [GeneratedRegex("^(?=.{1,63}$)[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex IdPattern();
}
