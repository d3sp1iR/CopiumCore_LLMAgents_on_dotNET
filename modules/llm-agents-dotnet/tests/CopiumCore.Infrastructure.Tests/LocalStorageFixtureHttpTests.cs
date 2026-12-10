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
    public async Task LocalFixtureServesSnapshotMemoryProposalAndEventsOverHttp()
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
        Assert.Equal("ИУ5-31Б", current.Attributes["groupCode"].Value.GetString());
        var events = await client.GetEventsAsync(42);
        Assert.Contains(events, item => item.EventType == "ProposalCommitted" && item.SubjectId == pending.ProposalId);

        var reset = await http.PostAsync("/__fixture/reset", null);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Equal(42UL, (await client.GetHeadRevisionAsync()).Revision);
        Assert.Empty(await client.GetEventsAsync(0));

        await app.StopAsync();
    }
}
