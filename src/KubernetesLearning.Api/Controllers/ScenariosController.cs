using KubernetesLearning.Scenarios.Catalog;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Mvc;

namespace KubernetesLearning.Api.Controllers;

[ApiController]
[Route("api/scenarios")]
public sealed class ScenariosController(ScenarioCatalog catalog) : ControllerBase
{
    [EndpointSummary("Every scenario, easiest first.")]
    [HttpGet]
    public ListScenariosResponse List()
    {
        var response = new ListScenariosResponse();
        response.Scenarios.AddRange(catalog.Scenarios.Select(ToSummary));
        return response;
    }

    [EndpointSummary("One scenario with its steps, without its hints' text, solutions or helper notes.")]
    [HttpGet("{id}")]
    public IActionResult Get(string id) => catalog.Find(id) is { } scenario ? Ok(ToDetail(scenario)) : NotFound();

    private static ScenarioSummary ToSummary(ScenarioDefinition scenario)
    {
        var summary = new ScenarioSummary
        {
            Id = scenario.Id,
            Title = scenario.Title,
            Level = scenario.Level,
            Summary = scenario.Summary,
            Status = ProgressStatus.NotStarted,
        };
        summary.Prerequisites.AddRange(scenario.Prerequisites);
        return summary;
    }

    private static ScenarioDetail ToDetail(ScenarioDefinition scenario)
    {
        var detail = new ScenarioDetail { Summary = ToSummary(scenario) };
        detail.Steps.AddRange(scenario.Steps.Select(ToStepInfo));
        return detail;
    }

    private static StepInfo ToStepInfo(ScenarioStep step)
    {
        var info = new StepInfo
        {
            Id = step.Id,
            Goal = step.Goal,
            Optional = step.Optional,
            HintCount = (uint)step.Hints.Count,
        };
        info.CheckTitles.AddRange(step.Checks.Select(check => check.Title));
        return info;
    }
}
