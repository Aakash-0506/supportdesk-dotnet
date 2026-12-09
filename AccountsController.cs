using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace SupportDesk;

public sealed record DeskSettings(bool DemoEnabled, bool RegistrationEnabled);
public sealed record AccountView(int Id, string Name, string Email, string Role);
public sealed record AccountInput(
    [Required, StringLength(80)] string Name,
    [Required, StringLength(200), EmailAddress] string Email,
    [Required, StringLength(100, MinimumLength = 12)] string Password,
    string? Role);
public sealed record ResetPasswordInput(
    [Required, EmailAddress, StringLength(200)] string Email,
    [Required, StringLength(64, MinimumLength = 64)] string Token,
    [Required, StringLength(100, MinimumLength = 12)] string NewPassword);

[ApiController]
[Route("api/accounts")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountsController(DeskDb db, IPasswordHasher<DeskUser> hasher, DeskSettings settings) : ControllerBase
{
    [HttpGet]
    [Authorize(Roles = Roles.Admin)]
    public Task<List<AccountView>> List(CancellationToken ct) => db.Users.AsNoTracking().Where(user => !user.IsDemo)
        .OrderBy(user => user.Name).Select(user => new AccountView(user.Id, user.Name, user.Email, user.Role)).ToListAsync(ct);

    [HttpPost]
    [Authorize(Roles = Roles.Admin)]
    [Consumes("application/json")]
    public Task<IActionResult> Provision(AccountInput input, CancellationToken ct)
    {
        if (input.Role is not (Roles.Agent or Roles.Employee))
            return Task.FromResult<IActionResult>(Problem(statusCode: 400, title: "Select Employee or Agent."));
        return Create(input, input.Role, ct);
    }

    [HttpPost("register")]
    [Consumes("application/json")]
    [EnableRateLimiting("AccountRequests")]
    public Task<IActionResult> Register(AccountInput input, CancellationToken ct) => settings.RegistrationEnabled
        ? Create(input, Roles.Employee, ct) : Task.FromResult<IActionResult>(NotFound());

    [HttpPost("{id:int}/reset-token")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<IActionResult> IssueResetToken(int id, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(item => item.Id == id && !item.IsDemo, ct);
        if (user is null) return NotFound();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        user.ResetTokenHash = Hash(token);
        user.ResetExpiresAt = DateTime.UtcNow.AddMinutes(30);
        await db.SaveChangesAsync(ct);
        return Ok(new { token, expiresAt = user.ResetExpiresAt });
    }

    [HttpPost("reset-password")]
    [Consumes("application/json")]
    [EnableRateLimiting("AccountRequests")]
    public async Task<IActionResult> Reset(ResetPasswordInput input, CancellationToken ct)
    {
        var email = NormalizeEmail(input.Email);
        var user = await db.Users.SingleOrDefaultAsync(item => item.Email == email && !item.IsDemo, ct);
        if (user?.ResetTokenHash is not { } hash || user.ResetExpiresAt is not { } expires ||
            expires <= DateTime.UtcNow || !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Hash(input.Token.Trim().ToUpperInvariant()))))
            return Problem(statusCode: 400, title: "The reset code is invalid or expired.");

        user.PasswordHash = hasher.HashPassword(user, input.NewPassword);
        user.SessionVersion = Guid.NewGuid();
        user.ResetTokenHash = null;
        user.ResetExpiresAt = null;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Problem(statusCode: 400, title: "The reset code has already been used."); }
        return NoContent();
    }

    private async Task<IActionResult> Create(AccountInput input, string role, CancellationToken ct)
    {
        var email = NormalizeEmail(input.Email);
        if (email.EndsWith("@supportdesk.local", StringComparison.Ordinal) || input.Name.Trim().Length == 0)
            return Problem(statusCode: 400, title: "Enter a name and a non-demo email address.");
        if (await db.Users.AnyAsync(item => item.Email == email, ct)) return EmailInUse();

        var user = new DeskUser { Email = email, Name = input.Name.Trim(), Role = role };
        user.PasswordHash = hasher.HashPassword(user, input.Password);
        db.Users.Add(user);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException exception) when (exception.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return EmailInUse();
        }
        return StatusCode(201, new AccountView(user.Id, user.Name, user.Email, user.Role));
    }

    private IActionResult EmailInUse() => Problem(statusCode: 409, title: "An account already uses that email address.");
    private static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
}

public static class AccountAdministration
{
    public static async Task BootstrapAsync(IServiceProvider services, DeskDb db)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var email = config["Admin:Email"]?.Trim().ToLowerInvariant();
        var password = config["Admin:Password"];
        if (string.IsNullOrEmpty(email) || await db.Users.AnyAsync(user => user.Role == Roles.Admin)) return;
        if (!new EmailAddressAttribute().IsValid(email) || email.Length > 200 ||
            email.EndsWith("@supportdesk.local", StringComparison.Ordinal) || password is null || password.Length is < 12 or > 100)
            throw new InvalidOperationException("Provide a valid Admin:Email and an Admin:Password of 12 to 100 characters.");
        if (await db.Users.AnyAsync(user => user.Email == email))
            throw new InvalidOperationException("The bootstrap email already belongs to a non-admin account.");

        var admin = new DeskUser { Email = email, Name = "Support administrator", Role = Roles.Admin };
        admin.PasswordHash = services.GetRequiredService<IPasswordHasher<DeskUser>>().HashPassword(admin, password);
        db.Users.Add(admin);
        await db.SaveChangesAsync();
    }
}
