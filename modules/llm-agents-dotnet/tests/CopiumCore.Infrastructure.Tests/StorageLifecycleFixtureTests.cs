using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class StorageLifecycleFixtureTests
{
    [Fact]
    public async Task HeadSnapshotMemoryProposalDecisionAndHistoricalReadRoundTrip()
    {
        var fixture = new StorageFixtureHandler();
        using var http = new HttpClient(fixture) { BaseAddress = new Uri("http://storage-fixture/") };
        var storage = new MetagraphStorageClient(http);

        var head = await storage.GetHeadRevisionAsync();
        var target = await storage.GetElementAsync("Atom#101", head.Revision, includeChildren: false, includeLinks: true);
        var source = await storage.GetElementAsync("Atom#202", head.Revision, includeChildren: false, includeLinks: false);
        var memory = await storage.PutMemoryItemAsync(new(
            new MemoryScopeDto("agent-1", "user-1", "session-1", "task-1"),
            "Episodic", "checked group code", "run-1", Tags: ["proposalCreated"], Source: "Atom#202@42", Author: "user-1"));
        var memories = await storage.SearchMemoryAsync(new(
            new MemoryScopeDto("agent-1", "user-1", "session-1", "task-1"), "Episodic", "group code", Limit: 5, Revision: head.Revision));
        using var payload = JsonDocument.Parse("{\"setAttributes\":{\"groupCode\":{\"dataType\":\"string\",\"value\":\"ИУ5-31Б\"}}}");
        var proposal = await storage.CreateProposalAsync(new("agent-1", head.Revision, "Use approved decision", [new("UpdateElement", target.Id, payload.RootElement)], "session-1"));
        var committed = await storage.DecideProposalAsync(proposal.ProposalId, new(true, "reviewer-1", "checked"));
        var oldTarget = await storage.GetElementAsync(target.Id, head.Revision, includeChildren: false, includeLinks: false);
        var newTarget = await storage.GetElementAsync(target.Id, committed.CommittedRevision, includeChildren: false, includeLinks: false);

        Assert.Equal(42UL, head.Revision);
        Assert.Equal(42UL, target.Revision);
        Assert.Equal(42UL, source.Revision);
        Assert.Equal("mem-1", memory.Id);
        Assert.Single(memories);
        Assert.Equal("remote-1", proposal.ProposalId);
        Assert.Equal("Pending", proposal.Status);
        Assert.Equal("Approved", committed.Status);
        Assert.Equal(43UL, committed.CommittedRevision);
        Assert.Equal(42UL, oldTarget.Revision);
        Assert.Equal(43UL, newTarget.Revision);
        Assert.Equal("null", oldTarget.Attributes["groupCode"].Value.GetRawText());
        Assert.Equal("ИУ5-31Б", newTarget.Attributes["groupCode"].Value.GetString());
        Assert.Equal(new[] { "head", "element", "element", "memory-put", "memory-search", "proposal", "decision", "element", "element" }, fixture.Calls);
    }

    private sealed class StorageFixtureHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string body;
            switch (request.Method.Method, path)
            {
                case ("GET", "/api/v1/revisions/head"):
                    Calls.Add("head");
                    body = "{\"revision\":42,\"committedAtUtc\":\"2026-12-08T00:00:00Z\"}";
                    break;
                case ("GET", "/api/v1/elements/Atom%23101"):
                case ("GET", "/api/v1/elements/Atom%23202"):
                    Calls.Add("element");
                    body = request.RequestUri.Query.Contains("revision=43")
                        ? "{\"id\":\"Atom#101\",\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":43,\"attributes\":{\"groupCode\":{\"dataType\":\"string\",\"value\":\"ИУ5-31Б\"}}}"
                        : "{\"id\":\"Atom#101\",\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":42,\"attributes\":{\"groupCode\":{\"dataType\":\"string\",\"value\":null}}}";
                    break;
                case ("POST", "/api/v1/memory/items"):
                    Calls.Add("memory-put");
                    body = "{\"id\":\"mem-1\",\"keyId\":\"key-1\",\"scope\":{\"agentId\":\"agent-1\",\"userId\":\"user-1\",\"sessionId\":\"session-1\",\"taskId\":\"task-1\"},\"memoryKind\":\"Episodic\",\"content\":\"checked group code\",\"tags\":[\"proposalCreated\"],\"source\":\"Atom#202@42\",\"revision\":42,\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}";
                    break;
                case ("POST", "/api/v1/memory/search"):
                    Calls.Add("memory-search");
                    body = "[{\"id\":\"mem-1\",\"keyId\":\"key-1\",\"scope\":{\"agentId\":\"agent-1\",\"userId\":\"user-1\",\"sessionId\":\"session-1\",\"taskId\":\"task-1\"},\"memoryKind\":\"Episodic\",\"content\":\"checked group code\",\"revision\":42,\"createdAtUtc\":\"2026-12-08T00:00:00Z\"}]";
                    break;
                case ("POST", "/api/v1/proposals"):
                    Calls.Add("proposal");
                    body = "{\"proposalId\":\"remote-1\",\"status\":\"Pending\",\"baseRevision\":42,\"operations\":[]}";
                    break;
                case ("POST", "/api/v1/proposals/remote-1/decision"):
                    Calls.Add("decision");
                    body = "{\"proposalId\":\"remote-1\",\"status\":\"Approved\",\"baseRevision\":42,\"committedRevision\":43,\"operations\":[]}";
                    break;
                default: return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
