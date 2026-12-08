using System.Security.Claims;

namespace KubernetesLearning.Api.Auth;

public static class ClaimsPrincipalExtensions
{
    /// <summary>The signed-in account's id from the cookie, or null when there is none.</summary>
    public static Guid? GetUserId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
