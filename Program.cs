using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SupportDesk;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
    options.Listen(IPAddress.Loopback, builder.Configuration.GetValue("Port", 5129)));
builder.Services.AddProblemDetails();
builder.Services.AddControllersWithViews()
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(
        new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.AddSignalR();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = "SupportDesk.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.SuppressReadingTokenFromFormBody = true;
});
builder.Services.AddRateLimiter(options =>
{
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
        title: "The screenshot service is busy. Try again in a moment.").ExecuteAsync(context.HttpContext));
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "SupportDesk.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.ExpireTimeSpan = TimeSpan.FromHours(4);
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
    options.UseSqlServer(builder.Configuration.GetConnectionString("SqlServer")));
builder.Services.AddOptions<TriageOptions>().BindConfiguration("Triage")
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
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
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
app.MapHub<TicketHub>("/hubs/tickets", options => options.CloseOnAuthenticationExpiration = true);

using (var scope = app.Services.CreateScope())
{
    await DemoData.InitializeAsync(scope.ServiceProvider);
}

await app.RunAsync();
