using System.Security.Claims;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KubernetesLearning.Api.Auth;

public static class SignInSetup
{
    public static IServiceCollection AddSignIn(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var methods = ReadMethods(configuration["Auth:Methods"], environment.IsDevelopment());
        var allowed = new AllowedEmails(configuration["Auth:AllowedEmails"]);
        if (!environment.IsDevelopment())
        {
            RequireClosedSite(methods, allowed);
        }

        services.AddSingleton(methods);
        services.AddSingleton(allowed);
        services.AddScoped<Accounts>();
        services.AddScoped<IAuthProvider, NameOnlyAuthProvider>();
        if (!methods.Offers(AuthMethod.Name))
        {
            services.Configure<MvcOptions>(options => options.Conventions.Add(new WithoutNameSignIn()));
        }

        var secure = environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        var authentication = services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "kubelab_auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = secure;
                options.ExpireTimeSpan = AuthCookie.IdleLimit;
                options.SlidingExpiration = true;
                options.Events.OnValidatePrincipal = context => KeepIfStillAllowedAsync(context, methods, allowed);
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });
        if (methods.Offers(AuthMethod.Github))
        {
            var client = ExternalSignIn.ReadClient(configuration, "GitHub");
            authentication.AddGitHub(ExternalSignIn.GitHub, options =>
            {
                ExternalSignIn.Configure(options, ExternalSignIn.GitHub, client, secure);
                options.Scope.Add("user:email");
                options.UserEmailsEndpoint = "";
            });
        }

        if (methods.Offers(AuthMethod.Google))
        {
            var client = ExternalSignIn.ReadClient(configuration, "Google");
            authentication.AddGoogle(ExternalSignIn.Google, options =>
                ExternalSignIn.Configure(options, ExternalSignIn.Google, client, secure));
        }

        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        return services;
    }

    private static void RequireClosedSite(SignInMethods methods, AllowedEmails allowed)
    {
        if (methods.Offers(AuthMethod.Name))
        {
            throw new InvalidOperationException("Auth__Methods can't hold name outside Development, because anyone could sign in as anyone.");
        }

        if (methods.Offered.Count == 0)
        {
            throw new InvalidOperationException("Auth__Methods needs github or google outside Development.");
        }

        if (allowed.IsEmpty)
        {
            throw new InvalidOperationException("Auth__AllowedEmails is empty, so nobody could sign in.");
        }
    }

    private static async Task KeepIfStillAllowedAsync(CookieValidatePrincipalContext context, SignInMethods methods, AllowedEmails allowed)
    {
        var stillAllowed = context.Principal?.FindFirstValue(ClaimTypes.Email) is { } email
            ? allowed.Among([email]).Count > 0
            : methods.Offers(AuthMethod.Name);
        var time = context.HttpContext.RequestServices.GetRequiredService<TimeProvider>();
        if (!stillAllowed || AuthCookie.IsTooOld(context.Properties, time))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync();
        }
    }

    private static SignInMethods ReadMethods(string? setting, bool development)
    {
        var names = (setting ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var methods = names.Length == 0
            ? development ? [AuthMethod.Name] : []
            : names.Select(name => name.ToLowerInvariant() switch
            {
                "name" => AuthMethod.Name,
                ExternalSignIn.GitHub => AuthMethod.Github,
                ExternalSignIn.Google => AuthMethod.Google,
                _ => throw new InvalidOperationException($"Auth__Methods can hold name, github and google, not '{name}'."),
            }).Distinct().ToArray();
        return new SignInMethods(methods);
    }
}
