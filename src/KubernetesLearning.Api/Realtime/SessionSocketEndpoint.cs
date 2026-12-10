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

        if (!IsSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var cancellationToken = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();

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
        }
    }
}
