using System.Net;
using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class LocalStorageFixtureHttpTests
{
    [Fact]
    public async Task LocalFixtureServesSnapshotProposalAndEventsOverHttp()
    {
        await using var app = StorageFixtureApp.Build([]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        var client = new MetagraphStorageClient(http);

        var head = await client.GetHeadRevisionAsync();
        var target = await client.GetElementAsync("Atom#101", head.Revision, includeChildren: false, includeLinks: true);
        Assert.Equal(42UL, head.Revision);
        Assert.Equal("Application", target.Type);
        using var payload = JsonDocument.Parse("{\"setAttributes\":{\"groupCode\":{\"dataType\":\"string\",\"value\":\"ИУ5-31Б\"}}}");
        var pending = await client.CreateProposalAsync(new("local-agent", head.Revision, "local fixture test", [new("UpdateElement", "Atom#101", payload.RootElement)]));
        Assert.Equal("Pending", pending.Status);
        var committed = await client.DecideProposalAsync(pending.ProposalId, new(true, "local-reviewer"));
        Assert.Equal("Approved", committed.Status);
        Assert.Equal(43UL, committed.CommittedRevision);
        var old = await client.GetElementAsync("Atom#101", 42, includeChildren: false, includeLinks: false);
        var current = await client.GetElementAsync("Atom#101", 43, includeChildren: false, includeLinks: false);
        Assert.Null(old.Attributes["groupCode"].Value.GetString());
        var unchangedDecision = await client.GetElementAsync("Atom#202", 43, includeChildren: false, includeLinks: true);
        Assert.Equal(42UL, unchangedDecision.Revision);
        Assert.Equal("ИУ5-31Б", current.Attributes["groupCode"].Value.GetString());
        var events = await client.GetEventsAsync(42);
        Assert.Contains(events, item => item.EventType == "ProposalCommitted" && item.SubjectId == pending.ProposalId);

        var reset = await http.PostAsync("/__fixture/reset", null);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(42UL, (await client.GetHeadRevisionAsync()).Revision);
        Assert.Empty(await client.GetEventsAsync(0));

        await app.StopAsync();
    }
    [Fact]
    public async Task LocalFixtureReadsNestedElementsAndRunsBoundedTypedQueries()
    {
        await using var app = StorageFixtureApp.Build([]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = Address(app.Services) };
        var client = new MetagraphStorageClient(http);

        var project = await client.GetElementAsync("MetaAtom#300", 42, includeChildren: true, includeLinks: false);
        Assert.Equal("Atom#101", Assert.Single(project.Children!));
        var query = new StructuredQueryRequest("Application",
            [new FilterClauseDto("id", "eq", new TypedLiteral("string", JsonSerializer.SerializeToElement("Atom#101")))],
            Traversals: [new TraversalStepDto("outbound", "supportedBy", "Decision", 2)],
            SelectFields: ["id", "groupCode"], Take: 1, Revision: 42);

        var result = await client.ExecuteStructuredQueryAsync(query);
        Assert.Equal(42UL, result.Revision);
        Assert.Equal(1L, result.TotalCount);
        var decision = Assert.Single(result.Rows!);
        Assert.Equal("Atom#202", decision["id"].GetString());
        Assert.Equal("ИУ5-31Б", decision["groupCode"].GetString());

        var reverse = await client.ExecuteStructuredQueryAsync(query with
        {
            ElementType = "Decision",
            Filters = [new FilterClauseDto("approved", "eq", new TypedLiteral("bool", JsonSerializer.SerializeToElement(true)))],
            Traversals = [new TraversalStepDto("inbound", "supportedBy", "Application")],
            SelectFields = null
        });
        Assert.Equal("Atom#101", Assert.Single(reverse.Elements!).Id);
        Assert.Empty((await client.ExecuteStructuredQueryAsync(query with { Skip = 1 })).Rows!);
        var invalid = await Assert.ThrowsAsync<HttpRequestException>(() => client.ExecuteStructuredQueryAsync(
            query with { Traversals = [new TraversalStepDto("outbound", "supportedBy", MaxDepth: 3)] }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Fact]
    public async Task GraphHistoryAndScopedMemorySurviveRestartAndMemoryCanBeReplayed()
    {
        var directory = Directory.CreateTempSubdirectory("copium-fixture-memory-");
        var settings = new[]
        {
            $"--StorageFixture:MemoryPath={Path.Combine(directory.FullName, "memory.json")}",
            $"--StorageFixture:GraphJournalPath={Path.Combine(directory.FullName, "graph.jsonl")}"
        };
        var factScope = new MemoryScopeDto("agent-a", "user-1");
        var episodeScope = new MemoryScopeDto("agent-a", "user-1", "session-1", "task-1");
        var fact = new MemoryPutRequest(factScope, "Semantic", "Group ИУ5-31Б", "fact:group",
            Source: "Atom#202@42.groupCode", Author: "reviewer", Tags: ["verified"]);
        MemoryItemDto storedFact;
        try
        {
            await using (var first = StorageFixtureApp.Build(settings))
            {
                first.Urls.Add("http://127.0.0.1:0");
                await first.StartAsync();
                using var http = new HttpClient { BaseAddress = Address(first.Services) };
                var client = new MetagraphStorageClient(http);
                storedFact = await client.PutMemoryItemAsync(fact);
                await client.PutMemoryItemAsync(new MemoryPutRequest(episodeScope, "Episodic", "Tool read", "run-17:1",
                    Source: "run:run-17", Author: "user-1"));
                using var payload = JsonDocument.Parse("""{"setAttributes":{"groupCode":{"dataType":"string","value":"ИУ5-31Б"}}}""");
                var proposal = await client.CreateProposalAsync(new("agent-a", 42, "persist fixture",
                    [new("UpdateElement", "Atom#101", payload.RootElement)]));
                Assert.Equal("Approved", (await client.DecideProposalAsync(proposal.ProposalId, new(true, "reviewer"))).Status);
                await first.StopAsync();
            }

            await using var second = StorageFixtureApp.Build(settings);
            second.Urls.Add("http://127.0.0.1:0");
            await second.StartAsync();
            using var restarted = new HttpClient { BaseAddress = Address(second.Services) };
            var clientAfterRestart = new MetagraphStorageClient(restarted);
            Assert.Equal(43UL, (await clientAfterRestart.GetHeadRevisionAsync()).Revision);
            Assert.Contains(await clientAfterRestart.GetEventsAsync(42), item => item.EventType == "ProposalCommitted");
            var prior = await clientAfterRestart.GetElementAsync("Atom#101", 42);
            var committed = await clientAfterRestart.GetElementAsync("Atom#101", 43);
            Assert.Null(prior.Attributes["groupCode"].Value.GetString());
            Assert.Equal("ИУ5-31Б", committed.Attributes["groupCode"].Value.GetString());
            var replay = await clientAfterRestart.PutMemoryItemAsync(fact);
            Assert.Equal(storedFact.Id, replay.Id);
            var factQuery = new MemorySearchRequest(factScope, "Semantic", "ИУ5-31Б", Tags: ["verified"]);
            var result = Assert.Single(await clientAfterRestart.SearchMemoryAsync(factQuery));
            Assert.Equal(fact.Source, result.Source);
            Assert.Equal(fact.Author, result.Author);
            Assert.Equal(storedFact.CreatedAtUtc, result.CreatedAtUtc);
            Assert.Empty(await clientAfterRestart.SearchMemoryAsync(factQuery with { Scope = factScope with { UserId = "user-2" } }));
            var episode = new MemorySearchRequest(episodeScope, "Episodic");
            Assert.Equal("run:run-17", Assert.Single(await clientAfterRestart.SearchMemoryAsync(episode)).Source);
            Assert.Empty(await clientAfterRestart.SearchMemoryAsync(episode with { Scope = episodeScope with { SessionId = "session-2" } }));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Uri Address(IServiceProvider services) =>
        new(services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

}
