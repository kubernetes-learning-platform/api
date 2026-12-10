using System.Net.WebSockets;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.Api.Sessions;
using KubernetesLearning.V1;
using Microsoft.EntityFrameworkCore;
using SessionEntity = KubernetesLearning.Api.Persistence.Entities.Session;

namespace KubernetesLearning.Api.Realtime;

// GET /ws/sessions/{id}: the live session's messages as binary ServerMessage frames, for the session's owner only.
public static class SessionSocketEndpoint
{
    private static readonly TimeSpan closeTimeout = TimeSpan.FromSeconds(5);

    public static IEndpointConventionBuilder MapSessionSocket(this IEndpointRouteBuilder app) =>
        app.Map("/ws/sessions/{id:guid}", HandleAsync);

    private static async Task HandleAsync(
        HttpContext context,
        Guid id,
        AppDbContext db,
        SessionRegistry registry,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILogger<SocketConnection> logger)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // Against cross-site WebSocket hijacking: another site's page could otherwise connect with our cookie.
        if (!IsSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var cancellationToken = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();

        // A browser can't read the status of a refused upgrade, so the refusal is a close code.
        var session = context.User.GetUserId() is { } userId
            ? await FindAsync(db, id, userId, cancellationToken)
            : null;
        if (session is null)
        {
            await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "Only the session's owner can connect.");
            return;
        }

        if (!SessionStatuses.IsActive(session.Status))
        {
            await SendEndedAsync(socket, session, time, cancellationToken);
            return;
        }

        var live = await registry.GetOrOpenAsync(session, cancellationToken);

        // The session may have ended while its LiveSession opened. Ending it again closes what just opened.
        var current = await FindAsync(db, id, session.UserId, cancellationToken);
        if (current is null || !SessionStatuses.IsActive(current.Status))
        {
            await registry.SessionEndedAsync(id, current?.EndReason is { } reason ? SessionStatuses.ToProto(reason) : SessionEndReason.Unspecified);
            await SendEndedAsync(socket, current ?? session, time, cancellationToken);
            return;
        }

        using var connection = new SocketConnection(socket, live, time, logger);
        await connection.RunAsync(lifetime.ApplicationStopping, cancellationToken);
    }

    private static Task<SessionEntity?> FindAsync(AppDbContext db, Guid id, Guid userId, CancellationToken cancellationToken) =>
        db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id && s.UserId == userId, cancellationToken);

    // Browsers always send Origin on a WebSocket upgrade. A client without one isn't a browser, so it can't be hijacked.
    private static bool IsSameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            return true;
        }

        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    // An ended session's socket gets its final status, then closes.
    private static async Task SendEndedAsync(WebSocket socket, SessionEntity session, TimeProvider time, CancellationToken cancellationToken)
    {
        var message = new ServerMessage
        {
            At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
            Actor = Actor.System,
            SessionStatus = SessionStatuses.From(session),
        };
        try
        {
            await socket.SendAsync(message.ToByteArray(), WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        }
        catch (WebSocketException)
        {
            return;
        }

        await CloseAsync(socket, WebSocketCloseStatus.NormalClosure, "The session has ended.");
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason)
    {
        using var timeout = new CancellationTokenSource(closeTimeout);
        try
        {
            await socket.CloseOutputAsync(status, reason, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            // The browser is already gone.
        }
    }
}
