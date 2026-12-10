using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Api;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Microsoft.AspNetCore.Builder;

namespace CopiumCore.Api.Tests;

public sealed class OwnerIsolationRestartTests
{
    [Fact]
    public async Task CreateAgentWithoutIdentityIsUnauthorized()
    {
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"]);
        app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/llm/v1/agents", Agent("unauthenticated"))).StatusCode);
    }

    [Fact]
    public async Task TwoOwnersAreIsolatedAfterAgentAndRunRestart()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-owner-{Guid.NewGuid():N}.db");
        try
        {
            string agentId, sessionId, runId;
            await using (var first = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services => services.AddSingleton<IAgentExecutor, DemoAgentExecutor>()))
            {
                first.Urls.Add("http://127.0.0.1:0"); await first.StartAsync();
                using var alice = Client(first, "alice", "operator");
                using var bob = Client(first, "bob", "operator");
                var created = await alice.PostAsJsonAsync("/api/llm/v1/agents", Agent("owner-agent"));
                var agent = await created.Content.ReadFromJsonAsync<JsonElement>(); agentId = agent.GetProperty("id").GetString()!;
                Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/llm/v1/agents/{agentId}")).StatusCode);
                var session = await (await alice.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId })).Content.ReadFromJsonAsync<JsonElement>();
                sessionId = session.GetProperty("sessionId").GetString()!;
                using var runRequest = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/runs") { Content = JsonContent.Create(new RunCreate(agentId, sessionId, "owner-task", "read")) };
                runRequest.Headers.Add("Idempotency-Key", "owner-run");
                var runResponse = await alice.SendAsync(runRequest);
                Assert.Equal(HttpStatusCode.Accepted, runResponse.StatusCode);
                runId = (await runResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString()!;
                Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/llm/v1/runs/{runId}")).StatusCode);
                var чужойKey = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/runs") { Content = JsonContent.Create(new RunCreate(agentId, sessionId, "owner-task-2", "read")) };
                чужойKey.Headers.Add("Idempotency-Key", "owner-key");
                Assert.Equal(HttpStatusCode.NotFound, (await bob.SendAsync(чужойKey)).StatusCode);
                using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/llm/v1/agents/{agentId}") { Content = JsonContent.Create(Agent("version-two")) };
                update.Headers.TryAddWithoutValidation("If-Match", "1");
                Assert.Equal(HttpStatusCode.OK, (await alice.SendAsync(update)).StatusCode);
                using var archive = new HttpRequestMessage(HttpMethod.Delete, $"/api/llm/v1/agents/{agentId}");
                archive.Headers.TryAddWithoutValidation("If-Match", "2");
                Assert.Equal(HttpStatusCode.NoContent, (await alice.SendAsync(archive)).StatusCode);
            }

            await using var second = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services => services.AddSingleton<IAgentExecutor, DemoAgentExecutor>());
            second.Urls.Add("http://127.0.0.1:0"); await second.StartAsync();
            using var restartedAlice = Client(second, "alice", "operator");
            using var restartedBob = Client(second, "bob", "operator");
            Assert.Equal(HttpStatusCode.NotFound, (await restartedAlice.GetAsync($"/api/llm/v1/agents/{agentId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await restartedBob.GetAsync($"/api/llm/v1/agents/{agentId}")).StatusCode);
            var persistedRun = await restartedAlice.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
            Assert.Equal("1", persistedRun.GetProperty("agentVersion").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await restartedBob.GetAsync($"/api/llm/v1/runs/{runId}")).StatusCode);
        }
        finally { if (File.Exists(database)) File.Delete(database); }
    }

    private static HttpClient Client(WebApplication app, string user, string role)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("X-User-Id", user); client.DefaultRequestHeaders.Add("X-Role", role);
        return client;
    }

    private static object Agent(string name) => new { name, purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true };
}
