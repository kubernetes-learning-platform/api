using KubernetesLearning.V1;
using Microsoft.AspNetCore.Mvc;

namespace KubernetesLearning.Api.Formatting;

/// <summary>
/// REST errors. Every failed request returns <see cref="Error"/> as its body, whether a controller,
/// model binding, routing or an unhandled exception produced it.
/// </summary>
public static class ApiErrors
{
    /// <summary>A controller result with an <see cref="Error"/> body.</summary>
    public static ObjectResult Result(int statusCode, ErrorCode code, string message, bool retryable = false) =>
        new(new Error { Code = code, Message = message, Retryable = retryable }) { StatusCode = statusCode };

    /// <summary>
    /// Registers the controllers with proto3 JSON bodies, and turns invalid requests into
    /// <see cref="ErrorCode.InvalidArgument"/>.
    /// </summary>
    public static IMvcBuilder AddProtoJsonControllers(this IServiceCollection services) =>
        services
            .AddControllers(options =>
            {
                options.InputFormatters.Insert(0, new ProtoJsonInputFormatter());
                options.OutputFormatters.Insert(0, new ProtoJsonOutputFormatter());
            })
            .ConfigureApiBehaviorOptions(options =>
            {
                options.InvalidModelStateResponseFactory = _ =>
                    Result(StatusCodes.Status400BadRequest, ErrorCode.InvalidArgument, "The request body is invalid.");
                // A bare NotFound() or Unauthorized() leaves the body empty, so UseErrorBodies writes Error
                // instead of ProblemDetails.
                options.SuppressMapClientErrors = true;
            });

    /// <summary>
    /// Writes <see cref="Error"/> for unhandled exceptions and for error responses that have no body,
    /// such as an unknown route or a refused sign-in.
    /// </summary>
    public static WebApplication UseErrorBodies(this WebApplication app)
    {
        app.UseExceptionHandler(handler => handler.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return WriteAsync(context.Response, ErrorCode.Internal, "Something went wrong on the server.");
        }));

        app.UseStatusCodePages(context =>
        {
            var response = context.HttpContext.Response;
            var (code, message) = Describe(response.StatusCode);
            return WriteAsync(response, code, message);
        });

        return app;
    }

    private static (ErrorCode Code, string Message) Describe(int statusCode) => statusCode switch
    {
        StatusCodes.Status401Unauthorized => (ErrorCode.Forbidden, "Sign in first."),
        StatusCodes.Status403Forbidden => (ErrorCode.Forbidden, "That isn't allowed."),
        StatusCodes.Status404NotFound => (ErrorCode.NotFound, "Not found."),
        StatusCodes.Status409Conflict => (ErrorCode.Conflict, "The request clashes with the current state."),
        StatusCodes.Status503ServiceUnavailable => (ErrorCode.Unavailable, "The service is unavailable. Try again later."),
        >= 500 => (ErrorCode.Internal, "Something went wrong on the server."),
        _ => (ErrorCode.InvalidArgument, "The request is invalid."),
    };

    private static Task WriteAsync(HttpResponse response, ErrorCode code, string message)
    {
        var error = new Error
        {
            Code = code,
            Message = message,
            Retryable = response.StatusCode == StatusCodes.Status503ServiceUnavailable,
        };
        response.ContentType = "application/json; charset=utf-8";
        return response.WriteAsync(ProtoJson.Format(error), response.HttpContext.RequestAborted);
    }
}
