using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace SupportDesk.Tests;

public sealed class TicketTests
{
    [Fact]
    public async Task EmployeeCannotReadAnotherTicketOrUpdateTheirOwn()
    {
        using var factory = new TestApp();
        using var owner = await SignIn(factory, "employee");
        using var other = await SignIn(factory, "employee2");
        var ticket = await Create(owner);
        var id = ticket.GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/tickets/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync($"/api/tickets/{id}", Update(ticket))).StatusCode);
    }

    [Fact]
    public async Task StaleRevisionReturnsConflict()
    {
        using var factory = new TestApp();
        using var owner = await SignIn(factory, "employee");
        using var agent = await SignIn(factory, "agent");
        var ticket = await Create(owner);
        var route = $"/api/tickets/{ticket.GetProperty("id").GetInt32()}";
        Assert.Equal(HttpStatusCode.OK, (await agent.PutAsJsonAsync(route, Update(ticket))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PutAsJsonAsync(route, Update(ticket))).StatusCode);
    }

    [Fact]
    public async Task AgentCanRetryManualReview()
    {
        using var factory = new TestApp();
        using var owner = await SignIn(factory, "employee");
        using var agent = await SignIn(factory, "agent");
        var ticket = await Create(owner);
        var id = ticket.GetProperty("id").GetInt32();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDb>();
            var saved = await db.Tickets.SingleAsync(item => item.Id == id);
            saved.TriageStatus = TriageStatus.ManualReview;
            await db.SaveChangesAsync();
        }
        var input = new { revision = ticket.GetProperty("revision").GetGuid() };
        var path = $"/api/tickets/{id}/triage/retry";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(path, input)).StatusCode);
        var response = await agent.PostAsJsonAsync(path, input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Pending", (await Json(response)).GetProperty("triageStatus").GetString());
    }

    [Fact]
    public async Task InternalNotesAreVisibleOnlyToAgentsAndDoNotStartTheResponseSla()
    {
        using var factory = new TestApp();
        using var owner = await SignIn(factory, "employee");
        using var agent = await SignIn(factory, "agent");
        var ticket = await Create(owner);
        var route = $"/api/tickets/{ticket.GetProperty("id").GetInt32()}";
        var internalNote = new { body = "Check the VPN configuration.", isInternalNote = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(route + "/comments", internalNote)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(route + "/comments", internalNote)).StatusCode);
        var ownerView = await Json(await owner.GetAsync(route));
        Assert.Empty(ownerView.GetProperty("comments").EnumerateArray());
        Assert.Equal(ticket.GetProperty("revision").GetGuid(), ownerView.GetProperty("revision").GetGuid());
        Assert.Equal(JsonValueKind.Null, ownerView.GetProperty("sla").GetProperty("firstResponseAt").ValueKind);
        Assert.Single((await Json(await agent.GetAsync(route))).GetProperty("comments").EnumerateArray());

        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(route + "/comments", new { body = "Please try reconnecting." })).StatusCode);
        var afterReply = await Json(await owner.GetAsync(route));
        Assert.Single(afterReply.GetProperty("comments").EnumerateArray());
        Assert.NotEqual(JsonValueKind.Null, afterReply.GetProperty("sla").GetProperty("firstResponseAt").ValueKind);
    }

    [Fact]
    public async Task AdminResetCodesAreSingleUseAndRevokeTheOldSession()
    {
        using var factory = new TestApp();
        using var employee = factory.CreateClient();
        using var admin = factory.CreateClient();
        const string email = "test-employee@example.test";
        const string password = "fixture-password-original";
        var registered = await employee.PostAsJsonAsync("/api/accounts/register", new { name = "Test employee", email, password });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var user = await Json(registered);
        Assert.Equal("Employee", user.GetProperty("role").GetString());
        Assert.Equal(HttpStatusCode.OK, (await employee.PostAsJsonAsync("/api/session", new { email, password })).StatusCode);
        var issuePath = $"/api/accounts/{user.GetProperty("id").GetInt32()}/reset-token";
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.PostAsync(issuePath, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/session",
            new { email = "test-admin@example.test", password = "fixture-password-admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(issuePath, null)).StatusCode);
        var issued = await SendProtected(admin, HttpMethod.Post, issuePath);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var token = (await Json(issued)).GetProperty("token").GetString();
        const string newPassword = "fixture-password-replacement";
        var reset = new { email, token, newPassword };
        Assert.Equal(HttpStatusCode.NoContent, (await employee.PostAsJsonAsync("/api/accounts/reset-password", reset)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await employee.GetAsync("/api/session")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await employee.PostAsJsonAsync("/api/accounts/reset-password", reset)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.PostAsJsonAsync("/api/session", new { email, password = newPassword })).StatusCode);
    }

    [Fact]
    public async Task BareNumbersMatchErrorTextAndExactTicketIds()
    {
        using var factory = new TestApp();
        using var owner = await SignIn(factory, "employee");
        var first = await Create(owner);
        var firstId = first.GetProperty("id").GetInt32();
        var statusCode = await Create(owner, $"HR portal reports HTTP 500 and reference code {firstId}");
        var secondId = statusCode.GetProperty("id").GetInt32();
        async Task<int[]> Ids(string search)
        {
            var result = await Json(await owner.GetAsync("/api/tickets?q=" + Uri.EscapeDataString(search)));
            return result.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray();
        }
        Assert.Contains(secondId, await Ids("500"));
        Assert.Equal(new[] { firstId, secondId }, (await Ids(firstId.ToString())).OrderBy(id => id));
        Assert.Equal(new[] { firstId }, await Ids($"#{firstId}"));
    }

    [Fact]
    public async Task ResolutionMetricsUseElapsedTimeAndExcludeReopenedTickets()
    {
        using var factory = new TestApp();
        using var agent = await SignIn(factory, "agent");
        var created = await Create(agent);
        var id = created.GetProperty("id").GetInt32();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDb>();
            foreach (var ticket in await db.Tickets.Where(item => item.ResolvedDurationSeconds != null).ToListAsync())
                ticket.ResolvedDurationSeconds = null;
            (await db.Tickets.SingleAsync(item => item.Id == id)).CreatedAt = DateTime.UtcNow.AddSeconds(-5);
            await db.SaveChangesAsync();
        }
        var route = $"/api/tickets/{id}";
        var resolved = await Json(await agent.PutAsJsonAsync(route, new { revision = created.GetProperty("revision").GetGuid(),
            status = "Resolved", category = "Network", priority = "Normal" }));
        var elapsed = (resolved.GetProperty("sla").GetProperty("resolvedAt").GetDateTime() -
            resolved.GetProperty("createdAt").GetDateTime()).TotalMinutes;
        var metrics = await Json(await agent.GetAsync("/api/tickets/metrics"));
        Assert.True(elapsed > 0);
        Assert.Equal(elapsed, metrics.GetProperty("averageResolutionMinutes").GetDouble(), 6);
        Assert.Equal(HttpStatusCode.OK, (await agent.PutAsJsonAsync(route, Update(resolved))).StatusCode);
        metrics = await Json(await agent.GetAsync("/api/tickets/metrics"));
        Assert.Equal(JsonValueKind.Null, metrics.GetProperty("averageResolutionMinutes").ValueKind);
    }

    [Fact]
    public async Task AdministratorCanRevokeDeactivateAndChangeRoleButCannotUseTickets()
    {
        using var factory = new TestApp();
        using var admin = factory.CreateClient();
        using var user = factory.CreateClient();
        var account = new { email = "lifecycle@example.test", password = "fixture-password-member", name = "Managed member" };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/session",
            new { email = "test-admin@example.test", password = "fixture-password-admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync("/api/tickets", new { title = "Forbidden", description = "Admin cannot create tickets." })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/hubs/tickets/negotiate?negotiateVersion=1", null)).StatusCode);

        var registered = await user.PostAsJsonAsync("/api/accounts/register", account);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var route = $"/api/accounts/{(await Json(registered)).GetProperty("id").GetInt32()}";
        Assert.Equal(HttpStatusCode.OK, (await user.PostAsJsonAsync("/api/session", account)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PatchAsJsonAsync(route, new { revokeSessions = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendProtected(admin, HttpMethod.Patch, route, new { revokeSessions = true })).StatusCode);
        var rejected = await user.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Contains(rejected.Headers.GetValues("Set-Cookie"), cookie => cookie.StartsWith("SupportDesk.Session=;"));
        Assert.Equal(HttpStatusCode.OK, (await user.PostAsJsonAsync("/api/session", account)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await SendProtected(admin, HttpMethod.Patch, route, new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync("/api/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.PostAsJsonAsync("/api/session", account)).StatusCode);
        var reactivated = await SendProtected(admin, HttpMethod.Patch, route, new { isActive = true, role = Roles.Agent });
        Assert.Equal(HttpStatusCode.OK, reactivated.StatusCode);
        Assert.Equal(Roles.Agent, (await Json(await user.PostAsJsonAsync("/api/session", account))).GetProperty("role").GetString());

        var ticket = await Create(user);
        var ticketRoute = $"/api/tickets/{ticket.GetProperty("id").GetInt32()}";
        var assigneeId = (await Json(reactivated)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await user.PutAsJsonAsync(ticketRoute, new
        {
            revision = ticket.GetProperty("revision").GetGuid(), status = "InProgress", category = "Network", priority = "High", assigneeId
        })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendProtected(admin, HttpMethod.Patch, route, new { role = Roles.Employee })).StatusCode);
        using var agent = await SignIn(factory, "agent");
        var unassigned = await Json(await agent.GetAsync(ticketRoute));
        Assert.Equal(JsonValueKind.Null, unassigned.GetProperty("assigneeId").ValueKind);
    }

    [Fact]
    public async Task LoginRehashesAnOlderPasswordAndUniqueEmailsAreEnforcedByTheDatabase()
    {
        using var factory = new TestApp();
        using var client = factory.CreateClient();
        const string email = "legacy-hash@example.test";
        const string password = "fixture-password-legacy";
        var legacyHasher = new PasswordHasher<DeskUser>(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeskDb>();
            var account = new DeskUser { Email = email, Name = "Legacy account", Role = Roles.Employee };
            account.PasswordHash = legacyHasher.HashPassword(account, password);
            db.Users.Add(account);
            await db.SaveChangesAsync();
            db.Users.Add(new DeskUser { Email = email, Name = "Duplicate account", Role = Roles.Employee });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/session", new { email, password })).StatusCode);
        using var read = factory.Services.CreateScope();
        var saved = await read.ServiceProvider.GetRequiredService<DeskDb>().Users.SingleAsync(user => user.Email == email);
        Assert.Equal(PasswordVerificationResult.Success, new PasswordHasher<DeskUser>().VerifyHashedPassword(saved, saved.PasswordHash, password));
    }

    [Fact]
    public async Task ProvisionRequiresAdministratorAndFormToken()
    {
        using var factory = new TestApp();
        using var admin = await SignInAdmin(factory);
        using var employee = await SignIn(factory, "employee");
        var input = new { name = "New agent", email = "provision@example.test", password = "fixture-password-agent", role = "Agent" };
        Assert.Equal(HttpStatusCode.Forbidden, (await SendProtected(employee, HttpMethod.Post, "/api/accounts", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/accounts", input)).StatusCode);
        var provisioned = await SendProtected(admin, HttpMethod.Post, "/api/accounts", input);
        Assert.Equal(HttpStatusCode.Created, provisioned.StatusCode);
        Assert.Equal("Agent", (await Json(provisioned)).GetProperty("role").GetString());
    }

    [Fact]
    public async Task LoginLockoutAppliesToOneAccountAndClearsAfterCooldown()
    {
        using var factory = new TestApp();
        using var client = factory.CreateClient();
        const string email = "employee@supportdesk.local";
        for (var attempt = 0; attempt < 5; attempt++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/session",
                new { email, password = "fixture-wrong-password" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/session",
            new { email, password = "SupportDesk!123" })).StatusCode);
        using var other = await SignIn(factory, "employee2");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeskDb>();
        var account = await db.Users.AsNoTracking().SingleAsync(item => item.Email == email);
        Assert.Equal(5, account.FailedLoginCount);
        Assert.True(account.LockedUntil > DateTime.UtcNow.AddMinutes(14));
        await db.Users.Where(item => item.Id == account.Id).ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.LockedUntil, DateTime.UtcNow.AddSeconds(-1)));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/session",
            new { email, password = "SupportDesk!123" })).StatusCode);
        var recovered = await db.Users.AsNoTracking().SingleAsync(item => item.Id == account.Id);
        Assert.Equal(0, recovered.FailedLoginCount);
        Assert.Null(recovered.LockedUntil);
    }

    [Fact]
    public async Task DraftUsesPublicThreadAndDoesNotCreateAComment()
    {
        var handler = new DraftFixture();
        using var factory = new TestApp(handler);
        using var employee = await SignIn(factory, "employee");
        using var agent = await SignIn(factory, "agent");
        var ticket = await Create(employee, "VPN disconnects during calls");
        var route = $"/api/tickets/{ticket.GetProperty("id").GetInt32()}";
        Assert.Equal(HttpStatusCode.Created, (await employee.PostAsJsonAsync(route + "/comments",
            new { body = "Public follow-up: disconnects after 10 minutes. api_key=synthetic-secret" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(route + "/comments",
            new { body = "Internal note must never be sent", isInternalNote = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendProtected(employee, HttpMethod.Post, route + "/ai-draft")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsync(route + "/ai-draft", null)).StatusCode);
        var result = await SendProtected(agent, HttpMethod.Post, route + "/ai-draft");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var draft = await Json(result);
        Assert.Equal("Please share when the VPN disconnects.", draft.GetProperty("reply").GetString());
        Assert.Equal("Ai", draft.GetProperty("source").GetString());
        Assert.Contains("Public follow-up", handler.ProviderInput);
        Assert.Contains("[REDACTED]", handler.ProviderInput);
        Assert.DoesNotContain("synthetic-secret", handler.ProviderInput);
        Assert.DoesNotContain("Internal note", handler.ProviderInput);
        Assert.Equal(2, (await Json(await agent.GetAsync(route))).GetProperty("comments").GetArrayLength());
    }

    [Fact]
    public async Task SimilarTicketsReturnsOnlyResolvedMatchesAndPublicClosingReply()
    {
        using var factory = new TestApp();
        using var employee = await SignIn(factory, "employee");
        using var agent = await SignIn(factory, "agent");
        var target = await Create(employee, "VPN connection drops during calls");
        var peer = await Create(employee, "VPN connection drops on Wi-Fi");
        var open = await Create(employee, "VPN connection drops in the evening");
        var peerId = peer.GetProperty("id").GetInt32();
        var peerPath = $"/api/tickets/{peerId}";
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(peerPath + "/comments", new { body = "Public closing reply" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await agent.PostAsJsonAsync(peerPath + "/comments",
            new { body = "Private closing note", isInternalNote = true })).StatusCode);
        var latest = await Json(await agent.GetAsync(peerPath));
        Assert.Equal(HttpStatusCode.OK, (await agent.PutAsJsonAsync(peerPath, new
        {
            revision = latest.GetProperty("revision").GetGuid(), status = "Resolved", category = "Network", priority = "Normal"
        })).StatusCode);
        var route = $"/api/tickets/{target.GetProperty("id").GetInt32()}/similar";
        Assert.Equal(HttpStatusCode.Forbidden, (await employee.GetAsync(route)).StatusCode);
        var results = (await Json(await agent.GetAsync(route))).EnumerateArray().ToArray();
        Assert.DoesNotContain(results, result => result.GetProperty("id").GetInt32() == open.GetProperty("id").GetInt32());
        Assert.Equal("Public closing reply", Assert.Single(results, result => result.GetProperty("id").GetInt32() == peerId)
            .GetProperty("closingReply").GetString());
    }

    private static async Task<HttpClient> SignInAdmin(TestApp factory)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/session",
            new { email = "test-admin@example.test", password = "fixture-password-admin" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static async Task<HttpResponseMessage> SendProtected(HttpClient client, HttpMethod method, string path, object? input = null)
    {
        var state = await Json(await client.GetAsync("/api/session/antiforgery"));
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-Token", state.GetProperty("token").GetString());
        if (input is not null) request.Content = JsonContent.Create(input);
        return await client.SendAsync(request);
    }

    private static async Task<HttpClient> SignIn(TestApp factory, string account)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.PostAsJsonAsync("/api/session", new { email = $"{account}@supportdesk.local", password = "SupportDesk!123" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static async Task<JsonElement> Create(HttpClient client, string title = "VPN disconnects")
    {
        using var response = await client.PostAsJsonAsync("/api/tickets", new
        {
            title, description = "I cannot stay connected during calls."
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static object Update(JsonElement ticket) => new
    {
        revision = ticket.GetProperty("revision").GetGuid(), status = "InProgress", category = "Network", priority = "High"
    };

    private static Task<JsonElement> Json(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed class DraftFixture : HttpMessageHandler
    {
        public string ProviderInput { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            var root = body!.RootElement;
            Assert.Equal("ticket_reply", root.GetProperty("response_format").GetProperty("json_schema").GetProperty("name").GetString());
            ProviderInput = root.GetProperty("messages")[1].GetProperty("content").GetString()!;
            var content = JsonSerializer.Serialize(new { reply = "Please share when the VPN disconnects." });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } })
            };
        }
    }

    private sealed class TestApp(DraftFixture? provider = null) : WebApplicationFactory<Program>
    {
        private readonly SqliteConnection sqlite = new("Data Source=:memory:;Foreign Keys=True");
        private string? sqlConnection;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Demo:Enabled", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:Email"] = "test-admin@example.test", ["Admin:Password"] = "fixture-password-admin",
                ["Triage:Mode"] = provider is null ? "Demo" : "OpenAI",
                ["Triage:Endpoint"] = "http://localhost/fixture", ["Triage:ApiKey"] = "fixture"
            }));
            if (Environment.GetEnvironmentVariable("SUPPORTDESK_TEST_SQLSERVER") is { Length: > 0 } server)
                sqlConnection = new SqlConnectionStringBuilder(server) { InitialCatalog = "SupportDeskTest_" + Guid.NewGuid().ToString("N") }.ConnectionString;
            else
                sqlite.Open();
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbContextOptionsConfiguration<DeskDb>>();
                services.AddDbContext<DeskDb>(options =>
                {
                    if (sqlConnection is null) options.UseSqlite(sqlite);
                    else options.UseSqlServer(sqlConnection);
                });
                var worker = services.Single(item => item.ImplementationType == typeof(TriageWorker));
                services.Remove(worker);
                if (provider is not null) services.AddHttpClient<TriageEngine>().ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            sqlite.Dispose();
            if (sqlConnection is not null)
            {
                using var db = new DeskDb(new DbContextOptionsBuilder<DeskDb>().UseSqlServer(sqlConnection).Options);
                db.Database.EnsureDeleted();
                sqlConnection = null;
            }
        }
    }
}
