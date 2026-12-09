using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        var issued = await admin.PostAsync(issuePath, null);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var token = (await Json(issued)).GetProperty("token").GetString();
        const string newPassword = "fixture-password-replacement";
        var reset = new { email, token, newPassword };
        Assert.Equal(HttpStatusCode.NoContent, (await employee.PostAsJsonAsync("/api/accounts/reset-password", reset)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await employee.GetAsync("/api/session")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await employee.PostAsJsonAsync("/api/accounts/reset-password", reset)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await employee.PostAsJsonAsync("/api/session", new { email, password = newPassword })).StatusCode);
    }

    private static async Task<HttpClient> SignIn(TestApp factory, string account)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.PostAsJsonAsync("/api/session", new { email = $"{account}@supportdesk.local", password = "SupportDesk!123" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static async Task<JsonElement> Create(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/tickets", new
        {
            title = "VPN disconnects", description = "I cannot stay connected during calls."
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await Json(response);
    }

    private static object Update(JsonElement ticket) => new
    {
        revision = ticket.GetProperty("revision").GetGuid(), status = "InProgress", category = "Network", priority = "High"
    };

    private static Task<JsonElement> Json(HttpResponseMessage response) => response.Content.ReadFromJsonAsync<JsonElement>();

    private sealed class TestApp : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Demo:Enabled", "true");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Admin:Email"] = "test-admin@example.test", ["Admin:Password"] = "fixture-password-admin"
            }));
            var databaseName = Guid.NewGuid().ToString();
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDbContextOptionsConfiguration<DeskDb>>();
                services.AddDbContext<DeskDb>(options => options.UseInMemoryDatabase(databaseName));
                var worker = services.Single(item => item.ImplementationType == typeof(TriageWorker));
                services.Remove(worker);
            });
        }
    }
}
