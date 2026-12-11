using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace SupportDesk;

public sealed record LoginRequest(
    [Required, EmailAddress, StringLength(200)] string Email,
    [Required, StringLength(100)] string Password);

[ApiController]
[Route("api/session")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SessionController(DeskDb db, IPasswordHasher<DeskUser> hasher, IOptions<TriageOptions> triage,
    DeskSettings settings) : ControllerBase
{
    private const int MaximumFailedLogins = 5;

    [HttpPost]
    [Consumes("application/json")]
    [EnableRateLimiting("AccountRequests")]
    public async Task<IActionResult> Login(LoginRequest input, CancellationToken cancellationToken)
    {
        var email = input.Email.Trim().ToLowerInvariant();
        var now = DateTime.UtcNow;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Email == email, cancellationToken);
        if (user is null || !user.IsActive || (user.IsDemo && !settings.DemoEnabled) || user.LockedUntil > now)
            return InvalidCredentials();

        var eligible = db.Users.Where(item => item.Id == user.Id && item.IsActive &&
            item.SessionVersion == user.SessionVersion && (item.LockedUntil == null || item.LockedUntil <= now));
        var verification = hasher.VerifyHashedPassword(user, user.PasswordHash, input.Password);
        if (verification == PasswordVerificationResult.Failed)
        {
            var unlockAt = now.AddMinutes(15);
            await eligible.ExecuteUpdateAsync(update => update
                .SetProperty(item => item.FailedLoginCount, item => item.LockedUntil == null ? item.FailedLoginCount + 1 : 1)
                .SetProperty(item => item.LockedUntil, item => item.LockedUntil == null && item.FailedLoginCount >= MaximumFailedLogins - 1
                    ? unlockAt : (DateTime?)null), cancellationToken);
            return InvalidCredentials();
        }

        var updatedHash = verification == PasswordVerificationResult.SuccessRehashNeeded
            ? hasher.HashPassword(user, input.Password) : user.PasswordHash;
        var saved = await eligible.ExecuteUpdateAsync(update => update
            .SetProperty(item => item.PasswordHash, updatedHash)
            .SetProperty(item => item.FailedLoginCount, 0)
            .SetProperty(item => item.LockedUntil, (DateTime?)null), cancellationToken);
        if (saved == 0) return InvalidCredentials();

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.Name),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim(DeskClaims.SessionVersionClaim, user.SessionVersion.ToString())
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(new ClaimsPrincipal(identity));
        return Ok(new SessionView(user.Id, user.Name, user.Role, triage.Value.Mode != "Manual"));
    }

    private IActionResult InvalidCredentials() => Problem(statusCode: 401, title: "The email or password is incorrect.");

    [Authorize]
    [HttpGet]
    public SessionView Current() => new(User.UserId(), User.Identity!.Name!,
        User.FindFirstValue(ClaimTypes.Role)!, triage.Value.Mode != "Manual");

    [HttpGet("options")]
    public DeskSettings Options() => settings;

    [Authorize]
    [HttpGet("antiforgery")]
    public IActionResult FormToken([FromServices] IAntiforgery antiforgery) =>
        Ok(new { token = antiforgery.GetAndStoreTokens(HttpContext).RequestToken });

    [Authorize]
    [HttpDelete]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync();
        return NoContent();
    }
}

public sealed record SessionView(int Id, string Name, string Role, bool TriageEnabled);

public static class DeskClaims
{
    public const string SessionVersionClaim = "session_version";
    public static int UserId(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    public static Guid? SessionVersion(this ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(SessionVersionClaim), out var version) ? version : null;
}
