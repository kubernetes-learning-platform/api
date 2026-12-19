using System.Globalization;
using System.Security.Claims;
using KubernetesLearning.Api.Persistence.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace KubernetesLearning.Api.Auth;

public static class AuthCookie
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromDays(7);
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(14);

    private const string SignedInAt = "kubelab.signed_in_at";

    public static ClaimsPrincipal PrincipalFor(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.DisplayName),
        ];
        if (user.Email is { } email)
        {
            claims.Add(new Claim(ClaimTypes.Email, email));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static AuthenticationProperties Properties(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        return new AuthenticationProperties
        {
            IsPersistent = true,
            Items = { [SignedInAt] = time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) },
        };
    }

    public static bool IsTooOld(AuthenticationProperties properties, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentNullException.ThrowIfNull(time);
        return !properties.Items.TryGetValue(SignedInAt, out var text)
            || !long.TryParse(text, CultureInfo.InvariantCulture, out var seconds)
            || time.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(seconds) >= Lifetime;
    }
}
