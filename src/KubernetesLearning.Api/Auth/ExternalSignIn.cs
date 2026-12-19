using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace KubernetesLearning.Api.Auth;

internal static class ExternalSignIn
{
    public const string GitHub = "github";
    public const string Google = "google";

    private const string VerifiedEmail = "kubelab:verified_email";
    private const string GitHubName = "urn:github:name";
    private const string GitHubEmails = "https://api.github.com/user/emails?per_page=100";

    public static OAuthClient ReadClient(IConfiguration configuration, string section) =>
        new(Required(configuration, $"Auth:{section}:ClientId"), Required(configuration, $"Auth:{section}:ClientSecret"));

    public static void Configure(OAuthOptions options, string provider, OAuthClient client, CookieSecurePolicy secure)
    {
        options.ClientId = client.Id;
        options.ClientSecret = client.Secret;
        options.CallbackPath = $"/api/auth/callback/{provider}";
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = secure;
        options.Events.OnCreatingTicket = provider == GitHub ? AddGitHubEmailsAsync : AddGoogleEmailAsync;
        options.Events.OnTicketReceived = FinishAsync;
        options.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect(LoginPath("failed", context.Properties?.RedirectUri));
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"{key.Replace(":", "__", StringComparison.Ordinal)} is not set.");

    private static async Task AddGitHubEmailsAsync(OAuthCreatingTicketContext context)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, GitHubEmails);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        response.EnsureSuccessStatusCode();
        using var emails = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(context.HttpContext.RequestAborted),
            cancellationToken: context.HttpContext.RequestAborted);
        AddVerified(context, emails.RootElement.EnumerateArray()
            .Where(email => IsTrue(email, "verified"))
            .OrderByDescending(email => IsTrue(email, "primary"))
            .Select(email => email.GetString("email")));
    }

    private static Task AddGoogleEmailAsync(OAuthCreatingTicketContext context)
    {
        if (IsTrue(context.User, "email_verified"))
        {
            AddVerified(context, [context.User.GetString("email")]);
        }

        return Task.CompletedTask;
    }

    private static bool IsTrue(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static void AddVerified(OAuthCreatingTicketContext context, IEnumerable<string?> emails) =>
        context.Identity!.AddClaims(emails.OfType<string>().Select(email => new Claim(VerifiedEmail, email)));

    private static async Task FinishAsync(TicketReceivedContext context)
    {
        var services = context.HttpContext.RequestServices;
        var principal = context.Principal!;
        var emails = services.GetRequiredService<AllowedEmails>()
            .Among(principal.FindAll(VerifiedEmail).Select(claim => claim.Value));
        if (emails.Count == 0)
        {
            context.Response.Redirect(LoginPath("not_allowed", context.ReturnUri));
            context.HandleResponse();
            return;
        }

        var subject = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new InvalidOperationException($"{context.Scheme.Name} sent no account id.");
        var user = await services.GetRequiredService<Accounts>().FindOrCreateAsync(
            context.Scheme.Name, subject, DisplayName(principal, emails[0]), emails, context.HttpContext.RequestAborted);
        context.Principal = AuthCookie.PrincipalFor(user);
        context.Properties = AuthCookie.Properties(services.GetRequiredService<TimeProvider>());
    }

    private static string LoginPath(string error, string? next)
    {
        var query = QueryString.Create("error", error);
        return "/login" + (next is null or "/" ? query : query.Add("next", next));
    }

    private static string DisplayName(ClaimsPrincipal principal, string email)
    {
        string?[] candidates = [principal.FindFirstValue(GitHubName), principal.FindFirstValue(ClaimTypes.Name)];
        return candidates.Select(Clean).FirstOrDefault(name => name.Length > 0) ?? Clean(email.Split('@')[0]);
    }

    private static string Clean(string? name)
    {
        var visible = string.Concat((name ?? "").Where(character => !char.IsControl(character))).Trim();
        if (visible.Length <= User.MaxDisplayNameLength)
        {
            return visible;
        }

        var length = char.IsHighSurrogate(visible[User.MaxDisplayNameLength - 1]) ? User.MaxDisplayNameLength - 1 : User.MaxDisplayNameLength;
        return visible[..length].TrimEnd();
    }
}
