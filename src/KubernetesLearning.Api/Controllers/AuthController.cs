using KubernetesLearning.Api.Auth;
using KubernetesLearning.Api.Formatting;
using KubernetesLearning.Api.Persistence;
using KubernetesLearning.V1;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using UserEntity = KubernetesLearning.Api.Persistence.Entities.User;

namespace KubernetesLearning.Api.Controllers;

[ApiController]
[Route("api/auth")]
public sealed class AuthController(IAuthProvider authProvider, SignInMethods methods, AppDbContext db, TimeProvider time) : ControllerBase
{
    [AllowAnonymous]
    [EndpointSummary("The ways to sign in here.")]
    [HttpGet("methods")]
    public IActionResult Methods() => Ok(new AuthMethods { Methods = { methods.Offered } });

    [AllowAnonymous]
    [EndpointSummary("Sends the browser to GitHub or Google to sign in.")]
    [HttpGet("login/{provider}")]
    public IActionResult LoginWith(string provider, string? next)
    {
        var method = provider switch
        {
            ExternalSignIn.GitHub => AuthMethod.Github,
            ExternalSignIn.Google => AuthMethod.Google,
            _ => AuthMethod.Unspecified,
        };
        if (!methods.Offers(method))
        {
            return NotFound();
        }

        var local = next is ['/', ..] && Url.IsLocalUrl(next) ? next : "/";
        return Challenge(new AuthenticationProperties { RedirectUri = local }, provider);
    }

    [AllowAnonymous]
    [EndpointSummary("Signs in with a name, creating the account if needed. Development only.")]
    [HttpPost("login")]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await authProvider.SignInAsync(request, cancellationToken);
        if (result.User is not { } user)
        {
            return ApiErrors.Result(StatusCodes.Status400BadRequest, ErrorCode.InvalidArgument, result.Refusal!);
        }

        await HttpContext.SignInAsync(AuthCookie.PrincipalFor(user), AuthCookie.Properties(time));
        return Ok(ToMessage(user));
    }

    [EndpointSummary("Signs out by deleting the cookie.")]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        return NoContent();
    }

    [EndpointSummary("The signed-in account, or 401.")]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } id
            || await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken) is not { } user)
        {
            await HttpContext.SignOutAsync();
            return Unauthorized();
        }

        return Ok(ToMessage(user));
    }

    private static User ToMessage(UserEntity user) => new() { Id = user.Id.ToString(), DisplayName = user.DisplayName };
}
