using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class RunCapacityTests
{
    [Fact]
    public async Task ExcessRequestIsRejectedAndCanBeAdmittedAfterCapacityFrees()
    {
        var executor = new BlockingFirstRun();
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:MaxActiveRuns=1", "--CopiumCore:MaxQueuedRuns=1"],
            services => services.AddSingleton<IAgentExecutor>(executor));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("X-User-Id", "capacity-user");
        client.DefaultRequestHeaders.Add("X-Role", "operator,admin");
        using var agentResponse = await client.PostAsJsonAsync("/api/llm/v1/agents", new
        {
            name = "capacity", purpose = "probe", modelProfile = "fixture", systemInstruction = "test",
            toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true
        });
        Assert.Equal(HttpStatusCode.Created, agentResponse.StatusCode);
        var agent = await agentResponse.Content.ReadFromJsonAsync<JsonElement>();
        var agentId = agent.GetProperty("id").GetString()!;
        var sessions = new string[3];
        for (var i = 0; i < sessions.Length; i++)
        {
            using var response = await client.PostAsJsonAsync("/api/llm/v1/sessions", new SessionCreate(agentId));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            sessions[i] = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!;
        }

        async Task<HttpResponseMessage> Submit(int slot)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/runs");
            request.Headers.TryAddWithoutValidation("Idempotency-Key", $"capacity-{slot}");
            request.Content = JsonContent.Create(new RunCreate(agentId, sessions[slot], $"task-{slot}", "test"));
            return await client.SendAsync(request);
        }

        using var first = await Submit(0);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var queued = await Submit(1);
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
        var queuedId = (await queued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString();
        var queuedState = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{queuedId}");
        Assert.Equal("queued", queuedState.GetProperty("status").GetString());

        var timer = Stopwatch.StartNew();
        using var rejected = await Submit(2);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), $"Queue rejection took {timer.Elapsed}.");
        Assert.Equal("QUEUE_FULL", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        executor.Release.TrySetResult();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{queuedId}", timeout.Token))
            .GetProperty("status").GetString() != "succeeded")
            await Task.Delay(10, timeout.Token);

        using var retried = await Submit(2);
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);
    }

    private sealed class BlockingFirstRun : IAgentExecutor
    {
        private int calls;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return new ExecutionResult("insufficientEvidence", "capacity probe", [], []);
        }
    }
}
