using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.Scenarios.Catalog;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Session = KubernetesLearning.V1.Session;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Controllers;

[ApiController]
[Route("api/sessions")]
public sealed class SessionsController(SessionService sessions, ScenarioCatalog scenarios) : ControllerBase
{
    [EndpointSummary("Starts a session, or answers 409 while another one is active and 503 while sandboxes can't be asked for.")]
    [HttpPost]
    public async Task<IActionResult> Start(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateSessionRequest? request,
        CancellationToken cancellationToken)
    {
        var scenarioId = request is { HasScenarioId: true } ? request.ScenarioId : null;
        if (scenarioId is not null && scenarios.Find(scenarioId) is null)
        {
            return ApiErrors.Result(StatusCodes.Status404NotFound, ErrorCode.NotFound, "That scenario doesn't exist.");
        }

        return await sessions.StartAsync(CurrentUserId, scenarioId, cancellationToken) switch
        {
            { Session: { } session } => CreatedAtAction(nameof(Get), new { id = session.Id }, ToMessage(session)),
            { Refusal: { Code: ErrorCode.Conflict } refusal } =>
                ApiErrors.Result(StatusCodes.Status409Conflict, refusal.Code, refusal.Message, refusal.Retryable),
            { Refusal: { } refusal } =>
                ApiErrors.Result(StatusCodes.Status503ServiceUnavailable, refusal.Code, refusal.Message, refusal.Retryable),
            _ => throw new InvalidOperationException("A session start returned neither a session nor a refusal."),
        };
    }

    [EndpointSummary("This account's sessions, newest first.")]
    [HttpGet]
    public async Task<ListSessionsResponse> List(CancellationToken cancellationToken)
    {
        var response = new ListSessionsResponse();
        response.Sessions.AddRange((await sessions.ListAsync(CurrentUserId, cancellationToken)).Select(ToMessage));
        return response;
    }

    [EndpointSummary("One of this account's sessions.")]
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        await sessions.FindAsync(CurrentUserId, id, cancellationToken) is { } session
            ? Ok(ToMessage(session))
            : NotFound();

    [EndpointSummary("Ends one of this account's sessions.")]
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> End(Guid id, CancellationToken cancellationToken) =>
        await sessions.EndAsync(CurrentUserId, id, cancellationToken) is { } session
            ? Ok(ToMessage(session))
            : NotFound();

    private Guid CurrentUserId => User.GetUserId() ?? throw new InvalidOperationException("The cookie has no user id.");

    private static Session ToMessage(SessionEntity session)
    {
        var message = new Session
        {
            Id = session.Id.ToString(),
            Phase = session.Status switch
            {
                SessionState.Queued => SessionPhase.Queued,
                SessionState.Starting => SessionPhase.Starting,
                SessionState.Live => SessionPhase.Live,
                SessionState.Reconnecting => SessionPhase.Reconnecting,
                SessionState.Ended => SessionPhase.Ended,
                SessionState.Failed => SessionPhase.Failed,
                _ => SessionPhase.Unspecified,
            },
            CreatedAt = Timestamp.FromDateTimeOffset(session.CreatedAt),
        };
        if (session.ScenarioId is not null)
        {
            message.ScenarioId = session.ScenarioId;
        }

        if (session.StartedAt is { } startedAt)
        {
            message.StartedAt = Timestamp.FromDateTimeOffset(startedAt);
        }

        if (session.EndedAt is { } endedAt)
        {
            message.EndedAt = Timestamp.FromDateTimeOffset(endedAt);
        }

        return message;
    }
}
