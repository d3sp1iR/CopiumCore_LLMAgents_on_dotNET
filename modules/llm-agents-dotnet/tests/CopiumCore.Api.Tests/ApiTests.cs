using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Api;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class ApiTests
{
    [Fact]
    public async Task DecisionResponseLossIsReconciledFromRemoteCommitEvent()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        var handler = new StorageHandler { ProposalLifecycle = true, LoseDecisionResponse = true };
        try
        {
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", "--Metagraph:BaseUrl=http://storage.test", $"--CopiumCore:SqlitePath={database}"], services =>
            {
                services.AddSingleton<MetagraphStorageClient>(_ => new MetagraphStorageClient(new HttpClient(handler) { BaseAddress = new Uri("http://storage.test") }));
                services.AddSingleton<IAgentExecutor, ImmediateExecutor>();
            });
            app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "loss-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString()!;
            JsonElement run = default;
            for (var i = 0; i < 100; i++) { run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}"); if (run.GetProperty("status").GetString() == "succeeded") break; await Task.Delay(20); }
            var approve = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            approve.Headers.TryAddWithoutValidation("If-Match", "1"); approve.Headers.Add("Idempotency-Key", "loss-decision"); approve.Headers.Add("X-User-Id", "reviewer-1"); approve.Headers.Add("X-Role", "reviewer");
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(approve)).StatusCode);
            var reconciling = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal("reconciling", reconciling.GetProperty("status").GetString());
            handler.LoseDecisionResponse = false;
            using var reconciliation = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/reconcile");
            reconciliation.Headers.Add("X-User-Id", "reviewer-1");
            reconciliation.Headers.Add("X-Role", "reviewer");
            var reconcile = await client.SendAsync(reconciliation);
            Assert.Equal(HttpStatusCode.OK, reconcile.StatusCode);
            var final = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal("approved", final.GetProperty("status").GetString());
            Assert.Equal(43, final.GetProperty("committedRevision").GetInt64());
        }
        finally { if (File.Exists(database)) File.Delete(database); }
    }

    [Fact]
    public async Task StorageProposalLifecyclePersistsRemoteIdAndCommittedRevision()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        var handler = new StorageHandler { ProposalLifecycle = true };
        try
        {
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", "--Metagraph:BaseUrl=http://storage.test", $"--CopiumCore:SqlitePath={database}"], services =>
            {
                services.AddSingleton<MetagraphStorageClient>(_ => new MetagraphStorageClient(new HttpClient(handler) { BaseAddress = new Uri("http://storage.test") }));
                services.AddSingleton<IAgentExecutor, ImmediateExecutor>();
            });
            app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "storage-lifecycle");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString()!;
            JsonElement run = default;
            for (var i = 0; i < 100; i++) { run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}"); if (run.GetProperty("status").GetString() == "succeeded") break; await Task.Delay(20); }
            Assert.Equal("succeeded", run.GetProperty("status").GetString());
            var proposal = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal("remote-1", proposal.GetProperty("remoteProposalId").GetString());
            Assert.Equal(42, proposal.GetProperty("snapshotRevision").GetInt64());
            using var approve = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            approve.Headers.TryAddWithoutValidation("If-Match", "1"); approve.Headers.Add("Idempotency-Key", "storage-approve"); approve.Headers.Add("X-User-Id", "reviewer-1"); approve.Headers.Add("X-Role", "reviewer");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(approve)).StatusCode);
            proposal = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal("approved", proposal.GetProperty("status").GetString()); Assert.Equal(43, proposal.GetProperty("committedRevision").GetInt64());
            var events = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite/audit");
            Assert.Equal("approve", Assert.Single(events.GetProperty("items").EnumerateArray()).GetProperty("action").GetString());
        }
        finally { if (File.Exists(database)) File.Delete(database); }
    }

    [Fact]
    public async Task StorageConfigurationRegistersTransportWithoutEnablingGraphWriter()
    {
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--Metagraph:BaseUrl=http://127.0.0.1:5080"]);
        Assert.NotNull(app.Services.GetService<MetagraphStorageClient>());
        Assert.NotNull(app.Services.GetService<ISnapshotGraphReader>());
        Assert.Null(app.Services.GetService<IChangeWriter>());
    }

    [Fact]
    public async Task StorageEndpointsValidateAndDelegateToConfiguredClient()
    {
        var handler = new StorageHandler();
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--Metagraph:BaseUrl=http://storage.test"], services =>
            services.AddSingleton<MetagraphStorageClient>(_ => new MetagraphStorageClient(new HttpClient(handler) { BaseAddress = new Uri("http://storage.test") })));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");

        var query = await client.PostAsJsonAsync("/api/llm/v1/storage/query", new { take = 1 });
        Assert.Equal(HttpStatusCode.OK, query.StatusCode);
        Assert.Equal("/api/v1/query/structured", handler.LastPath);

        var memory = await client.PostAsJsonAsync("/api/llm/v1/storage/memory", new { scope = new { agentId = "agent-1" }, memoryKind = "Episodic", content = "hello" });
        Assert.Equal(HttpStatusCode.OK, memory.StatusCode);
        Assert.Equal("/api/v1/memory/items", handler.LastPath);

        var invalid = await client.PostAsJsonAsync("/api/llm/v1/storage/query", new { take = 0 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task StorageEndpointsReportUnavailableWithoutStorageConfiguration()
    {
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        var response = await client.PostAsJsonAsync("/api/llm/v1/storage/query", new { take = 1 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("DEPENDENCY_UNAVAILABLE", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task AgentCrudUsesOptimisticVersioningAndArchivesOnDelete()
    {
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        var create = await client.PostAsJsonAsync("/api/llm/v1/agents", new
        {
            name = "crud-agent", purpose = "test", modelProfile = "demo", systemInstruction = "test",
            toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("1", created.GetProperty("version").GetString());

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/llm/v1/agents/{id}")).StatusCode);
        var listed = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/agents");
        Assert.Contains(id, listed.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/llm/v1/agents/{id}")
        {
            Content = JsonContent.Create(new
            {
                name = "updated-agent", purpose = "updated", modelProfile = "demo", systemInstruction = "updated",
                toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true
            })
        };
        update.Headers.TryAddWithoutValidation("If-Match", "1");
        var updatedResponse = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, updatedResponse.StatusCode);
        var updated = await updatedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("2", updated.GetProperty("version").GetString());
        Assert.Equal("updated-agent", updated.GetProperty("name").GetString());

        using var staleDelete = new HttpRequestMessage(HttpMethod.Delete, $"/api/llm/v1/agents/{id}");
        staleDelete.Headers.TryAddWithoutValidation("If-Match", "1");
        Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(staleDelete)).StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"/api/llm/v1/agents/{id}");
        delete.Headers.TryAddWithoutValidation("If-Match", "2");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delete)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/llm/v1/agents/{id}")).StatusCode);
        var afterArchive = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/agents");
        Assert.DoesNotContain(id, afterArchive.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task DemoRunIsIdempotentAndSerializesSession()
    {
        var executor = new BlockingExecutor();
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true"], services => services.AddSingleton<IAgentExecutor>(executor));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        var agentResponse = await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true });
        Assert.Equal(HttpStatusCode.Created, agentResponse.StatusCode);
        var agent = await agentResponse.Content.ReadFromJsonAsync<JsonElement>();
        var agentId = agent.GetProperty("id").GetString()!;
        var sessionResponse = await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId });
        Assert.Equal(HttpStatusCode.Created, sessionResponse.StatusCode);
        var session = await sessionResponse.Content.ReadFromJsonAsync<JsonElement>();
        var sessionId = session.GetProperty("sessionId").GetString()!;
        var request = new RunCreate(agentId, sessionId, "task", "input");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "key-1");
        var first = await client.PostAsJsonAsync("/api/llm/v1/runs", request);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var accepted = await first.Content.ReadFromJsonAsync<JsonElement>();
        var id = accepted.GetProperty("runId").GetString();
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = await client.PostAsJsonAsync("/api/llm/v1/runs", request);
        Assert.Equal(id, (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("runId").GetString());
        var conflict = await client.PostAsJsonAsync("/api/llm/v1/runs", request with { Input = "other" });
        Assert.Equal("IDEMPOTENCY_CONFLICT", (await conflict.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "key-2");
        var busy = await client.PostAsJsonAsync("/api/llm/v1/runs", request);
        Assert.Equal("SESSION_BUSY", (await busy.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        executor.Release.SetResult();
        for (var i = 0; i < 100; i++)
        {
            var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{id}");
            if (run.GetProperty("status").GetString() == "succeeded")
            {
                Assert.Equal("proposalCreated", run.GetProperty("result").GetProperty("outcome").GetString());
                var proposal = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-1");
                Assert.Equal("pendingReview", proposal.GetProperty("status").GetString());
                Assert.Equal("doc-9", proposal.GetProperty("evidence")[0].GetProperty("objectId").GetString());
                Assert.Equal("1", executor.Request!.Agent.Version);
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail("Run did not complete");
    }

    [Fact]
    public async Task SqliteReviewUsesEtagAndIdempotency()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        try
        {
            var executor = new ImmediateExecutor();
            var sink = new RecordingSink();
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services =>
            {
                services.AddSingleton<IAgentExecutor>(executor);
                services.AddSingleton<IEventSink>(sink);
            });
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agentResponse = await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true });
            var agent = await agentResponse.Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "sqlite-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString();
            for (var i = 0; i < 100; i++)
            {
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                if (run.GetProperty("status").GetString() == "succeeded") break;
                await Task.Delay(20);
            }
            var proposalResponse = await client.GetAsync("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal(HttpStatusCode.OK, proposalResponse.StatusCode);
            var proposal = await proposalResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, proposal.GetProperty("version").GetInt32());
            var indexed = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/by-source/doc-9");
            Assert.Contains("proposal-sqlite", indexed.GetProperty("items").EnumerateArray().Select(item => item.GetString()));
            for (var i = 0; i < 100 && !sink.Events.Any(item => item.EventId == "evt-proposal-sqlite"); i++) await Task.Delay(20);
            Assert.Contains(sink.Events, item => item.Type == "llm.proposal.created" && item.AggregateId == "proposal-sqlite");
            var createdCount = sink.Events.Count(item => item.EventId == "evt-proposal-sqlite");
            await Task.Delay(300);
            Assert.Equal(createdCount, sink.Events.Count(item => item.EventId == "evt-proposal-sqlite"));
            using var approve = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            using var unauthorized = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            unauthorized.Headers.TryAddWithoutValidation("If-Match", "1"); unauthorized.Headers.Add("Idempotency-Key", "unauthorized");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(unauthorized)).StatusCode);
            approve.Headers.TryAddWithoutValidation("If-Match", "1"); approve.Headers.Add("Idempotency-Key", "approve-1");
            approve.Headers.Add("X-User-Id", "reviewer-1"); approve.Headers.Add("X-Role", "reviewer");
            var decision = await client.SendAsync(approve);
            Assert.Equal(HttpStatusCode.Accepted, decision.StatusCode);
            var decidedProposal = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite");
            Assert.Equal(2, decidedProposal.GetProperty("version").GetInt32());
            Assert.Equal("approved", decidedProposal.GetProperty("status").GetString());
            var audit = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite/audit");
            Assert.Equal(1, audit.GetProperty("items").GetArrayLength());
            Assert.Equal("approve", audit.GetProperty("items")[0].GetProperty("action").GetString());
            Assert.Equal("approved", audit.GetProperty("items")[0].GetProperty("status").GetString());
            using var replay = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            replay.Headers.TryAddWithoutValidation("If-Match", "1"); replay.Headers.Add("Idempotency-Key", "approve-1");
            replay.Headers.Add("X-User-Id", "reviewer-1"); replay.Headers.Add("X-Role", "reviewer");
            Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(replay)).StatusCode);
            using var conflict = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/proposal-sqlite/approve");
            conflict.Headers.TryAddWithoutValidation("If-Match", "1"); conflict.Headers.Add("Idempotency-Key", "approve-2");
            conflict.Headers.Add("X-User-Id", "reviewer-1"); conflict.Headers.Add("X-Role", "reviewer");
            Assert.Equal(HttpStatusCode.Conflict, (await client.SendAsync(conflict)).StatusCode);
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task ConcurrentApproveAndRejectHaveOneDecisionAndOneGraphEffect()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        await using var graph = TestGraphApp.Build([]);
        graph.Urls.Add("http://127.0.0.1:0");
        await graph.StartAsync();
        try
        {
            var graphAddress = graph.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var api = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}", $"--Graph:Url={graphAddress}"],
                services => services.AddSingleton<IAgentExecutor, GraphProposalExecutor>());
            api.Urls.Add("http://127.0.0.1:0");
            await api.StartAsync();
            var apiAddress = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(apiAddress) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "concurrent-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString();
            for (var i = 0; i < 100; i++)
            {
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                if (run.GetProperty("status").GetString() == "succeeded") break;
                await Task.Delay(20);
            }

            using var approve = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/graph-proposal/approve");
            approve.Headers.TryAddWithoutValidation("If-Match", "1");
            approve.Headers.Add("Idempotency-Key", "concurrent-approve");
            using var reject = new HttpRequestMessage(HttpMethod.Post, "/api/llm/v1/proposals/graph-proposal/reject");
            reject.Headers.TryAddWithoutValidation("If-Match", "1");
            reject.Headers.Add("Idempotency-Key", "concurrent-reject");
            approve.Headers.Add("X-User-Id", "reviewer-1"); approve.Headers.Add("X-Role", "reviewer");
            reject.Headers.Add("X-User-Id", "reviewer-1"); reject.Headers.Add("X-Role", "reviewer");
            var responses = await Task.WhenAll(client.SendAsync(approve), client.SendAsync(reject));
            Assert.Equal(1, responses.Count(response => response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK));
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Conflict));
            var proposal = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/graph-proposal");
            var status = proposal.GetProperty("status").GetString();
            Assert.Contains(status, new[] { "approved", "rejected" });

            using var graphClient = new HttpClient { BaseAddress = new Uri(graphAddress) };
            var target = await graphClient.GetFromJsonAsync<JsonElement>("/objects/req-17");
            if (status == "approved")
            {
                Assert.Equal("ИУ5-31Б", target.GetProperty("attributes").GetProperty("groupCode").GetString());
                Assert.Equal("8", target.GetProperty("version").GetString());
            }
            else
            {
                Assert.Equal(JsonValueKind.Null, target.GetProperty("attributes").GetProperty("groupCode").ValueKind);
                Assert.Equal("7", target.GetProperty("version").GetString());
            }
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task StalenessExplainsChangedEvidenceVersion()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        try
        {
            var executor = new ImmediateExecutor();
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services =>
            {
                services.AddSingleton<IAgentExecutor>(executor);
                services.AddSingleton<IGraphReader, ChangedVersionGraphReader>();
            });
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "stale-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString();
            for (var i = 0; i < 100; i++)
            {
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                if (run.GetProperty("status").GetString() == "succeeded") break;
                await Task.Delay(20);
            }
            var response = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/proposal-sqlite/staleness");
            Assert.True(response.GetProperty("stale").GetBoolean());
            Assert.Equal("SOURCE_VERSION_CHANGED", response.GetProperty("reasons")[0].GetProperty("code").GetString());
            Assert.Equal("3", response.GetProperty("reasons")[0].GetProperty("expectedVersion").GetString());
            Assert.Equal("4", response.GetProperty("reasons")[0].GetProperty("actualVersion").GetString());
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task CancelledRunIsPersisted()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        try
        {
            var executor = new BlockingExecutor();
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services => services.AddSingleton<IAgentExecutor>(executor));
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "cancel-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString()!;
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancel = await client.PostAsync($"/api/llm/v1/runs/{runId}/cancel", null);
            Assert.Equal(HttpStatusCode.Accepted, cancel.StatusCode);
            for (var i = 0; i < 100; i++)
            {
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                if (run.GetProperty("status").GetString() == "cancelled") return;
                await Task.Delay(20);
            }
            Assert.Fail("Run was not cancelled");
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task TimedOutRunIsPersisted()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        try
        {
            var executor = new BlockingExecutor();
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services => services.AddSingleton<IAgentExecutor>(executor));
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
            var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "timeout-run");
            var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input", 1))).Content.ReadFromJsonAsync<JsonElement>();
            var runId = accepted.GetProperty("runId").GetString()!;
            for (var i = 0; i < 100; i++)
            {
                var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                if (run.GetProperty("status").GetString() == "timedOut")
                {
                    Assert.Equal("RUN_TIMEOUT", run.GetProperty("errorCode").GetString());
                    return;
                }
                await Task.Delay(20);
            }
            Assert.Fail("Run did not time out");
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task InterruptedRunIsRecoveredAfterRestart()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        try
        {
            await using (var first = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"]))
            {
                var runStore = first.Services.GetRequiredService<IRunStore>();
                var request = new RunCreate("agent-1", "session-1", "task", "input");
                var agent = new AgentDefinition("agent-1", "1", "agent", "test", "demo", "test", [],
                    JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), true);
                await runStore.SaveRunAsync(new RunEntry("run-interrupted", request, agent) { Status = "running" });
            }

            await using var second = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"]);
            second.Urls.Add("http://127.0.0.1:0");
            await second.StartAsync();
            var address = second.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
            var recovered = await client.GetFromJsonAsync<JsonElement>("/api/llm/v1/runs/run-interrupted");
            Assert.Equal("failed", recovered.GetProperty("status").GetString());
            Assert.Equal("RUN_INTERRUPTED", recovered.GetProperty("errorCode").GetString());
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task CompletedRunSurvivesApiRestart()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-{Guid.NewGuid():N}.db");
        string runId;
        try
        {
            await using (var first = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"], services => services.AddSingleton<IAgentExecutor>(new ImmediateExecutor())))
            {
                first.Urls.Add("http://127.0.0.1:0");
                await first.StartAsync();
                var address = first.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
                var agent = await (await client.PostAsJsonAsync("/api/llm/v1/agents", new { name = "agent", purpose = "test", modelProfile = "demo", systemInstruction = "test", toolAllowlist = Array.Empty<string>(), memoryPolicy = new { }, accessPolicy = new { }, enabled = true })).Content.ReadFromJsonAsync<JsonElement>();
                var session = await (await client.PostAsJsonAsync("/api/llm/v1/sessions", new { agentId = agent.GetProperty("id").GetString() })).Content.ReadFromJsonAsync<JsonElement>();
                client.DefaultRequestHeaders.Add("Idempotency-Key", "restart-run");
                var accepted = await (await client.PostAsJsonAsync("/api/llm/v1/runs", new RunCreate(agent.GetProperty("id").GetString()!, session.GetProperty("sessionId").GetString()!, "task", "input"))).Content.ReadFromJsonAsync<JsonElement>();
                runId = accepted.GetProperty("runId").GetString()!;
                for (var i = 0; i < 100; i++)
                {
                    var run = await client.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
                    if (run.GetProperty("status").GetString() == "succeeded") break;
                    await Task.Delay(20);
                }
            }

            await using var second = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"]);
            second.Urls.Add("http://127.0.0.1:0");
            await second.StartAsync();
            var secondAddress = second.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var restartedClient = new HttpClient { BaseAddress = new Uri(secondAddress) };
            restartedClient.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); restartedClient.DefaultRequestHeaders.Add("X-Role", "operator");
            var persisted = await restartedClient.GetFromJsonAsync<JsonElement>($"/api/llm/v1/runs/{runId}");
            Assert.Equal("succeeded", persisted.GetProperty("status").GetString());
        }
        finally
        {
            if (File.Exists(database)) File.Delete(database);
        }
    }

    [Fact]
    public async Task DemoMustBeExplicitlyEnabled()
    {
        await using var app = ApiApp.Build([]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-User-Id", "demo-user"); client.DefaultRequestHeaders.Add("X-Role", "operator");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/llm/v1/agents")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/ready")).StatusCode);
    }

    private sealed class StorageHandler : HttpMessageHandler
    {
        public string? LastPath { get; private set; }
        public bool ProposalLifecycle { get; set; }
        public bool LoseDecisionResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPath = request.RequestUri!.AbsolutePath;
            var json = LastPath switch
            {
                "/api/v1/revisions/head" => "{\"revision\":42,\"committedAtUtc\":\"2026-12-08T00:00:00Z\"}",
                "/api/v1/elements/doc-9" when ProposalLifecycle => """{"id":"doc-9","kind":"Atom","type":"Decision","revision":3,"attributes":{"groupCode":{"dataType":"string","value":"ИУ5-31Б"}}}""",
                "/api/v1/proposals" when ProposalLifecycle => "{\"proposalId\":\"remote-1\",\"status\":\"Pending\",\"baseRevision\":42,\"operations\":[]}",
                "/api/v1/proposals/remote-1/decision" when ProposalLifecycle => LoseDecisionResponse ? throw new HttpRequestException("simulated response loss") : "{\"proposalId\":\"remote-1\",\"status\":\"Approved\",\"baseRevision\":42,\"committedRevision\":43,\"operations\":[]}",
                "/api/v1/events/stream" when ProposalLifecycle => "[{\"eventId\":\"event-43\",\"revision\":43,\"eventType\":\"ProposalCommitted\",\"subjectId\":\"remote-1\",\"timestampUtc\":\"2026-12-08T00:00:00Z\"}]",
                "/api/v1/query/structured" => "{\"revision\":1,\"totalCount\":0,\"elements\":[]}",
                "/api/v1/memory/items" => "{\"id\":\"mem-1\",\"keyId\":\"key-1\",\"scope\":{\"agentId\":\"agent-1\"},\"memoryKind\":\"fact\",\"content\":\"hello\",\"tags\":[],\"revision\":1,\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}",
                "/api/v1/memory/search" => "[]",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
        }
    }

    private sealed class GraphProposalExecutor : IAgentExecutor
    {
        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            var source = new SourceRef("doc-9", "3", "groupCode");
            return Task.FromResult(new ExecutionResult("proposalCreated", "test", [source],
                [new PreparedProposal("graph-proposal", "req-17", "groupCode", JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"), "decision", [source])]));
        }
    }

    private sealed class RecordingSink : IEventSink
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<OutboxEvent> events = new();
        public IReadOnlyList<OutboxEvent> Events => events.ToArray();

        public Task PublishAsync(OutboxEvent eventItem, CancellationToken cancellationToken)
        {
            events.Enqueue(eventItem);
            return Task.CompletedTask;
        }
    }

    private sealed class ChangedVersionGraphReader : IGraphReader
    {
        public Task<GraphObject?> GetObjectAsync(string objectId, GraphReadContext context, CancellationToken cancellationToken)
        {
            var attributes = JsonSerializer.SerializeToElement(new { groupCode = (string?)null, decisionId = "doc-9" });
            return Task.FromResult<GraphObject?>(new GraphObject(objectId, "Application", "4", attributes));
        }
    }

    private sealed class ImmediateExecutor : IAgentExecutor
    {
        public Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            var source = new SourceRef("doc-9", "3", "groupCode");
            return Task.FromResult(new ExecutionResult("proposalCreated", "test", [source],
                [new PreparedProposal("proposal-sqlite", "req-17", "groupCode", JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"), "decision", [source])]));
        }
    }

    private sealed class BlockingExecutor : IAgentExecutor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExecutionRequest? Request { get; private set; }
        public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            Started.SetResult();
            await Release.Task.WaitAsync(cancellationToken);
            var source = new SourceRef("doc-9", "3", "groupCode");
            return new ExecutionResult("proposalCreated", "test", [source],
                [new PreparedProposal("proposal-1", "req-17", "groupCode", JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"), "decision", [source])]);
        }
    }
}
