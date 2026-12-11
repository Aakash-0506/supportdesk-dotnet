using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SupportDesk;

var builder = WebApplication.CreateBuilder(args);
var configuredUrls = builder.Configuration["urls"];
if (string.IsNullOrWhiteSpace(configuredUrls))
    builder.WebHost.UseUrls($"http://127.0.0.1:{builder.Configuration.GetValue("Port", 5129)}");
var demoEnabled = builder.Configuration.GetValue("Demo:Enabled", string.IsNullOrWhiteSpace(configuredUrls));
var secureCookies = builder.Configuration.GetValue("Cookies:RequireHttps", !demoEnabled);
var docsEnabled = builder.Configuration.GetValue("Docs:Enabled", demoEnabled);
var registrationEnabled = builder.Configuration.GetValue("Accounts:AllowRegistration", demoEnabled);
builder.Services.AddSingleton(new DeskSettings(demoEnabled, registrationEnabled));
if (builder.Configuration["Proxy:KnownAddress"] is { Length: > 0 } proxyAddress)
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Add(IPAddress.Parse(proxyAddress));
    });
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddControllersWithViews()
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(
        new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.AddSignalR();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = "SupportDesk.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    options.SuppressReadingTokenFromFormBody = true;
});
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("AccountRequests", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = demoEnabled ? 30 : 10,
            Window = TimeSpan.FromMinutes(1)
        }));
    options.AddPolicy("DraftRequests", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.UserId(), _ => new FixedWindowRateLimiterOptions { PermitLimit = 6, Window = TimeSpan.FromMinutes(1) }));
    options.AddConcurrencyLimiter(EvidenceLimits.UploadPolicy, limit =>
    {
        limit.PermitLimit = 2;
        limit.QueueLimit = 4;
        limit.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
    options.AddConcurrencyLimiter(EvidenceLimits.ReadPolicy, limit =>
    {
        limit.PermitLimit = 8;
        limit.QueueLimit = 8;
        limit.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
    options.OnRejected = (context, _) => new ValueTask(Results.Problem(
        statusCode: StatusCodes.Status429TooManyRequests,
        title: "Too many requests. Try again in a moment.").ExecuteAsync(context.HttpContext));
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "SupportDesk.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(builder.Configuration.GetValue("Cookies:LifetimeMinutes", 240));
        options.Events.OnValidatePrincipal = async context =>
        {
            var user = context.Principal!;
            var db = context.HttpContext.RequestServices.GetRequiredService<DeskDb>();
            var id = user.UserId();
            var account = await db.Users.AsNoTracking().Where(item => item.Id == id)
                .Select(item => new { item.SessionVersion, item.IsDemo, item.IsActive }).SingleOrDefaultAsync(context.HttpContext.RequestAborted);
            if (account is null || !account.IsActive || (!demoEnabled && account.IsDemo) || user.SessionVersion() != account.SessionVersion)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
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
builder.Services.AddAuthorization();
builder.Services.AddSingleton<IPasswordHasher<DeskUser>, PasswordHasher<DeskUser>>();
builder.Services.AddDbContext<DeskDb>(options =>
    options.UseSqlServer(DeskSchema.ConnectionString(builder.Configuration)));
builder.Services.AddOptions<TriageOptions>().BindConfiguration("Triage")
    .Validate(options => options.MaxCompletionTokens is >= 240 and <= 32768,
        "Triage:MaxCompletionTokens must be between 240 and 32768.")
    .Validate(options => options.Mode is "Demo" or "OpenAI" or "Manual",
        "Triage:Mode must be Demo, OpenAI or Manual.")
    .Validate(options => options.Mode != "OpenAI" ||
        (Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) &&
         (endpoint.Scheme == Uri.UriSchemeHttps || endpoint.IsLoopback) &&
         !string.IsNullOrWhiteSpace(options.ApiKey) && !string.IsNullOrWhiteSpace(options.Model)),
        "OpenAI mode requires an HTTPS endpoint (or local test endpoint), an API key and a model.")
    .ValidateOnStart();
builder.Services.AddHttpClient<TriageEngine>(client => client.Timeout = TimeSpan.FromSeconds(12));
builder.Services.AddScoped<TicketEvents>();
builder.Services.AddHostedService<TriageWorker>();

var app = builder.Build();
if (app.Configuration["Proxy:KnownAddress"] is { Length: > 0 }) app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    if (secureCookies && !context.Request.IsHttps && (context.Request.Path.StartsWithSegments("/api") ||
        context.Request.Path.StartsWithSegments("/hubs")))
    {
        await Results.Problem(statusCode: 400, title: "Use HTTPS to access SupportDesk.").ExecuteAsync(context);
        return;
    }
    if (!context.Request.Path.StartsWithSegments("/swagger"))
        context.Response.Headers.ContentSecurityPolicy =
            "default-src 'self'; script-src 'self'; style-src 'self'; object-src 'none'; frame-ancestors 'none'; base-uri 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next(context);
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();
app.MapHub<TicketHub>("/hubs/tickets", options => options.CloseOnAuthenticationExpiration = true);
if (docsEnabled)
{
    app.MapOpenApi();
    app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "SupportDesk API"));
}

using (var scope = app.Services.CreateScope())
{
    await DemoData.InitializeAsync(scope.ServiceProvider);
}

await app.RunAsync();

public partial class Program;
