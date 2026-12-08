using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence.Entities;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Session = KubernetesLearning.V1.Session;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Controllers;

/// <summary>
/// Start, list, open and end the signed-in user's sessions. Someone else's session answers 404.
/// </summary>
[ApiController]
[Authorize]
[Route("api/sessions")]
public sealed class SessionsController(SessionService sessions) : ControllerBase
{
    /// <summary>Starts a session. Without a scenario it's a blank cluster. 409 while another one is active.</summary>
    [HttpPost]
    public async Task<IActionResult> Start(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateSessionRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is { HasScenarioId: true })
        {
            return ApiErrors.Result(StatusCodes.Status404NotFound, ErrorCode.NotFound, "That scenario doesn't exist.");
        }

        var session = await sessions.StartAsync(CurrentUserId, cancellationToken);
        if (session is null)
        {
            return ApiErrors.Result(
                StatusCodes.Status409Conflict, ErrorCode.Conflict, "You already have an active session. End it first.");
        }

        return CreatedAtAction(nameof(Get), new { id = session.Id }, ToMessage(session));
    }

    /// <summary>This account's sessions, newest first.</summary>
    [HttpGet]
    public async Task<ListSessionsResponse> List(CancellationToken cancellationToken)
    {
        var response = new ListSessionsResponse();
        response.Sessions.AddRange((await sessions.ListAsync(CurrentUserId, cancellationToken)).Select(ToMessage));
        return response;
    }

    /// <summary>One of this account's sessions.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken) =>
        await sessions.FindAsync(CurrentUserId, id, cancellationToken) is { } session
            ? Ok(ToMessage(session))
            : NotFound();

    /// <summary>Ends one of this account's sessions. Ending an ended session changes nothing.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> End(Guid id, CancellationToken cancellationToken) =>
        await sessions.EndAsync(CurrentUserId, id, cancellationToken) is { } session
            ? Ok(ToMessage(session))
            : NotFound();

    // [Authorize] guarantees a signed-in user, whose cookie carries the id.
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
