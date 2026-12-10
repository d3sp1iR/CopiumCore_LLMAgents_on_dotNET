using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Api;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class RunLifetimeTests
{
    [Fact]
    public async Task SequentialRunsCompleteAfterRequestScopesAreDisposed()
    {
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", Agent())).Content.ReadFromJsonAsync<JsonElement>();
        var agentId = agent.GetProperty("id").GetString()!;
        var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId })).Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = session.GetProperty("sessionId").GetString()!;
        for (var i = 0; i < 5; i++)
        {
            using var post = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/runs") { Content = JsonContent.Create(new RunCreate(agentId, sessionId, $"task-{i}", "read")) };
            post.Headers.Add("Idempotency-Key", $"sequential-{i}");
            var response = await client.SendAsync(post);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var runId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
            var run = await WaitForTerminal(client, runId!);
            Assert.Equal("succeeded", run.GetProperty("status").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrDeadlinePreventsLateProposalFromNonCooperativeExecutor(bool deadline)
    {
        var executor = new LateExecutor();
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"], services => services.AddSingleton<IAgentExecutor>(executor));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", Agent())).Content.ReadFromJsonAsync<JsonElement>();
        var agentId = agent.GetProperty("id").GetString()!;
        var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId })).Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = session.GetProperty("sessionId").GetString()!;
        using var post = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/runs") { Content = JsonContent.Create(new RunCreate(agentId, sessionId, "task", "edit", deadline ? 100 : null)) };
        post.Headers.Add("Idempotency-Key", "late-run");
        var accepted = await (await client.SendAsync(post)).Content.ReadFromJsonAsync<JsonElement>();
        var runId = accepted.GetProperty("runId").GetString()!;
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (deadline) await executor.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        else Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync($"/api/llm/v1/runs/{runId}/cancel", null)).StatusCode);
        executor.Release.SetResult();
        var terminal = await WaitForTerminal(client, runId);
        Assert.Equal(deadline ? "timedOut" : "cancelled", terminal.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/llm/v1/proposals/late-proposal")).StatusCode);
    }

    private static object Agent() => new { name = "test", purpose = "test", modelProfile = "local", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true };

    private static async Task<JsonElement> WaitForTerminal(HttpClient client, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{id}", timeout.Token);
            if (run.GetProperty("status").GetString() is not ("queued" or "running")) return run;
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class LateExecutor : IAgentExecutor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Started.TrySetResult();
            await Release.Task;
            var source = new SourceRef("source", "1", "field");
            return new("proposalCreated", "late", [source], [new("late-proposal", "target", "field", JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement("value"), "reason", [source])]);
        }
    }
}
