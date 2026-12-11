using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace SupportDesk.Tests;

public sealed class TriageTests
{
    [Theory]
    [InlineData("VPN network is blocked company-wide", TicketCategory.Network, TicketPriority.Urgent)]
    [InlineData("Cannot sign in after password reset", TicketCategory.Access, TicketPriority.High)]
    [InlineData("Minor cosmetic issue with printed report", TicketCategory.Other, TicketPriority.Low)]
    public async Task DemoClassifiesTickets(string title, TicketCategory category, TicketPriority priority)
    {
        using var client = new HttpClient(new TestHandler((_, _) => throw new InvalidOperationException()));
        var suggestion = await Engine(client, "Demo").SuggestAsync(title, "Reported by an employee.", default);
        Assert.NotNull(suggestion);
        Assert.Equal(TriageSource.Demo, suggestion.Source);
        Assert.Equal(category, suggestion.Category);
        Assert.Equal(priority, suggestion.Priority);
    }

    [Fact]
    public async Task ProviderResponseTruncatesWithoutSplittingUnicode()
    {
        var summary = new string('a', 359) + "🚀 unexpected extra text";
        using var client = new HttpClient(new TestHandler((_, _) => Task.FromResult(Response(
            JsonSerializer.Serialize(new { category = "Network", priority = "High", summary })))));

        var suggestion = await Engine(client).SuggestAsync("VPN issue", "Network disconnects during calls.", default);
        Assert.NotNull(suggestion);
        Assert.Equal(new string('a', 359), suggestion.Summary);
        Assert.Equal(TriageSource.Ai, suggestion.Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-json")]
    [InlineData("{\"category\":\"Unrecognised\",\"priority\":\"High\",\"summary\":\"Test\"}")]
    public async Task RefusalOrInvalidResponseReturnsNoSuggestion(string? content)
    {
        using var client = new HttpClient(new TestHandler((_, _) => Task.FromResult(Response(content))));
        Assert.Null(await Engine(client).SuggestAsync("VPN issue", "Network disconnects during calls.", default));
    }

    [Fact]
    public async Task ProviderTimeoutReturnsNoSuggestion()
    {
        using var client = new HttpClient(new TestHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Response(null);
        })) { Timeout = TimeSpan.FromMilliseconds(30) };
        Assert.Null(await Engine(client).SuggestAsync("VPN issue", "Network disconnects during calls.", default));
    }

    [Fact]
    public async Task ReasoningBudgetIsConfigurableAndTruncationFallsBackToManualReview()
    {
        using var client = new HttpClient(new TestHandler(async (request, ct) =>
        {
            using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(ct);
            Assert.Equal(4096, body!.RootElement.GetProperty("max_completion_tokens").GetInt32());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                choices = new[] { new { finish_reason = "length", message = new { content = "partial JSON" } } }
            }) };
        }));
        var engine = new TriageEngine(client, Options.Create(new TriageOptions
        {
            Mode = "OpenAI", ApiKey = "fixture", Model = "fixture", Endpoint = "http://localhost/fixture", MaxCompletionTokens = 4096
        }), NullLogger<TriageEngine>.Instance);
        Assert.Null(await engine.SuggestAsync("VPN issue", "Network disconnects during calls.", default));
    }

    [Fact]
    public async Task ManualModeDoesNotOpenADatabaseScope()
    {
        using var worker = new TriageWorker(new NoDbScope(), Options.Create(new TriageOptions { Mode = "Manual" }),
            NullLogger<TriageWorker>.Instance);
        await worker.StartAsync(default);
        await worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ProviderReceivesOnlyBoundedRedactedLogExcerptsWhenEnabled()
    {
        const string diagnostic = "System.TimeoutException: waiting for the VPN tunnel";
        const string sensitive = "Authorization: Bearer example-auth-value\npassword=\"example-password-value\"\n" +
            "client_secret=example-client-secret;AccountKey=example-account-key\n" +
            "AWS_SECRET_ACCESS_KEY=example-aws-key\n{\"Cookie\":\"example-cookie-value\"}\n" +
            "url=https://support:example-url-password@example.test/path\n";
        var logs = new[] { Encoding.UTF8.GetBytes(new string('x', 5000) + "\n" + sensitive + diagnostic) };
        foreach (var allowLogs in new[] { false, true })
        {
            using var client = new HttpClient(new TestHandler(async (request, ct) =>
            {
                using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(ct);
                var input = body!.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
                using var fields = JsonDocument.Parse(input);
                var excerpt = fields.RootElement.GetProperty("logExcerpt").GetString();
                Assert.DoesNotContain("example-description-secret", input);
                if (allowLogs)
                {
                    Assert.NotNull(excerpt);
                    Assert.True(excerpt.Length <= 4096);
                    Assert.Contains(diagnostic, excerpt);
                    Assert.Contains("[REDACTED]", excerpt);
                    Assert.DoesNotContain("example-", excerpt);
                }
                else
                {
                    Assert.Null(excerpt);
                }
                return Response(JsonSerializer.Serialize(new { category = "Network", priority = "Normal",
                    summary = "VPN timeout", logFinding = "The stack trace reports a timeout." }));
            }));
            var engine = new TriageEngine(client, Options.Create(new TriageOptions
            {
                Mode = "OpenAI", ApiKey = "fixture", Model = "fixture", Endpoint = "http://localhost/fixture",
                IncludeLogExcerpts = allowLogs
            }), NullLogger<TriageEngine>.Instance);
            var suggestion = await engine.SuggestAsync("VPN issue", "password=example-description-secret", default, logs);
            Assert.NotNull(suggestion);
            Assert.Equal(allowLogs ? "The stack trace reports a timeout." : null, suggestion.LogFinding);
        }
    }

    [Fact]
    public async Task DemoCanDraftAndRecognizeALogWithoutCallingAProvider()
    {
        using var client = new HttpClient(new TestHandler((_, _) => throw new InvalidOperationException()));
        var engine = Engine(client, "Demo");
        var suggestion = await engine.SuggestAsync("VPN issue", "The network fails.", default,
            [Encoding.UTF8.GetBytes("System.NullReferenceException: an object was null")]);
        Assert.Contains("null-reference", suggestion!.LogFinding);
        var draft = await engine.DraftReplyAsync("VPN issue", "The network fails.", ["It happens every day."], default);
        Assert.Equal(TriageSource.Demo, draft!.Source);
        Assert.Contains("connection drops", draft.Reply);
    }

    private sealed class NoDbScope : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("Manual mode never polls the database.");
    }

    private static TriageEngine Engine(HttpClient client, string mode = "OpenAI") => new(client,
        Options.Create(new TriageOptions { Mode = mode, ApiKey = "fixture", Model = "fixture", Endpoint = "http://localhost/fixture" }),
        NullLogger<TriageEngine>.Instance);

    private static HttpResponseMessage Response(string? content) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } })
    };

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
