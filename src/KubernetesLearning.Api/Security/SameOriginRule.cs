namespace KubernetesLearning.Api.Security;

public static class SameOriginRule
{
    public static IApplicationBuilder UseSameOriginRule(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            if (OnlyReads(context.Request.Method) || context.Request.IsSameOrigin())
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });

    private static bool OnlyReads(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);
}
