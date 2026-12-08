using System.Security.Claims;
using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UserEntity = KubernetesLearning.Api.Persistence.Entities.User;

namespace KubernetesLearning.Api.Controllers;

/// <summary>
/// Sign-in, sign-out and the signed-in account. The account is kept in an encrypted cookie.
/// </summary>
[ApiController]
[Route("api/auth")]
public sealed class AuthController(IAuthProvider authProvider, AppDbContext db) : ControllerBase
{
    /// <summary>Signs in, finding or creating the account, and sets the cookie.</summary>
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await authProvider.SignInAsync(request, cancellationToken);
        if (result.User is not { } user)
        {
            return ApiErrors.Result(StatusCodes.Status400BadRequest, ErrorCode.InvalidArgument, result.Refusal!);
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.DisplayName),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        // Persistent, so the cookie outlives the browser and lasts the 7-day sliding expiry.
        await HttpContext.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });

        return Ok(ToMessage(user));
    }

    /// <summary>Signs out by deleting the cookie. Signing out twice is fine.</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        return NoContent();
    }

    /// <summary>The signed-in account, or 401.</summary>
    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
        {
            // The cookie names an account that no longer exists.
            await HttpContext.SignOutAsync();
            return Unauthorized();
        }

        return Ok(ToMessage(user));
    }

    private static User ToMessage(UserEntity user) => new() { Id = user.Id.ToString(), DisplayName = user.DisplayName };
}
