using System.Diagnostics;
using System.Text.Json;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Graph;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace CopiumCore.Api.Tests;

public sealed class IndexedFreshnessTests(ITestOutputHelper output)
{
    [Fact]
    public async Task IndexAndFullScanFindTheSameAffectedCardsUsingTheSameHttpValidator()
    {
        const int count = 100;
        const string changed = "doc-042";
        var fixture = new Dictionary<string, GraphObject>(StringComparer.Ordinal);
        var proposals = Enumerable.Range(1, count).Select(number =>
        {
            var app = $"req-{number:D3}";
            var doc = $"doc-{number:D3}";
            fixture[app] = Object(app, "Application", "7", new { decisionId = doc, groupCode = (string?)null });
            fixture[doc] = Object(doc, "Decision", "3", new { applicationId = app, groupCode = "ИУ5-31Б", approved = true });
            return new ProposalView($"proposal-{number:D3}", $"run-{number:D3}", "pendingReview", app, "groupCode",
                JsonSerializer.SerializeToElement<string?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"), "Approved decision",
                [new SourceRef(app, "7", "groupCode"), new SourceRef(app, "7", "decisionId"),
                 new SourceRef(doc, "3", "groupCode"), new SourceRef(doc, "3", "approved"), new SourceRef(doc, "3", "applicationId")]);
        }).ToArray();

        var reads = 0;
        await using var graph = WebApplication.CreateBuilder().Build();
        graph.Urls.Add("http://127.0.0.1:0");
        graph.MapGet("/objects/{id}", (string id) =>
        {
            Interlocked.Increment(ref reads);
            return fixture.TryGetValue(id, out var item) ? Results.Ok(item) : Results.NotFound();
        });
        await graph.StartAsync();
        var address = graph.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        var reader = new DemoGraphReader(http);
        var directory = Directory.CreateTempSubdirectory("copiumcore-index-");
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CopiumCore:SqlitePath"] = Path.Combine(directory.FullName, "test.db") }).Build();
        try
        {
            await using var store = new SqliteReviewStore(config, NullLogger<SqliteReviewStore>.Instance);
            foreach (var item in proposals)
                await store.SaveAsync(item);

            var original = fixture[changed];
            var cases = new[]
            {
                ("changed groupCode", Object(changed, "Decision", "4", new { applicationId = "req-042", groupCode = "ИУ5-32Б", approved = true }), true),
                ("revoked approval", Object(changed, "Decision", "4", new { applicationId = "req-042", groupCode = "ИУ5-31Б", approved = false }), true),
                ("unrelated title", Object(changed, "Decision", "4", new { applicationId = "req-042", groupCode = "ИУ5-31Б", approved = true, title = "Fixed typo" }), false),
                ("missing source", (GraphObject?)null, true)
            };

            foreach (var (scenario, changedDoc, shouldBlock) in cases)
            {
                fixture[changed] = original;
                if (changedDoc is null) fixture.Remove(changed);
                else fixture[changed] = changedDoc;

                for (var repetition = 0; repetition < 3; repetition++)
                {
                    reads = 0;
                    var timer = Stopwatch.StartNew();
                    var full = await CheckAsync(proposals, reader);
                    var fullMs = timer.Elapsed.TotalMilliseconds;
                    var fullReads = reads;

                    reads = 0;
                    timer.Restart();
                    var names = (await store.ProposalsBySourceAsync(changed)).ToHashSet(StringComparer.Ordinal);
                    var indexed = await CheckAsync(proposals.Where(proposal => names.Contains(proposal.Id)), reader);
                    var indexMs = timer.Elapsed.TotalMilliseconds;

                    Assert.Equal(shouldBlock ? ["proposal-042"] : Array.Empty<string>(), full);
                    Assert.Equal(full, indexed);
                    Assert.Equal(200, fullReads);
                    Assert.Equal(2, reads);
                    output.WriteLine($"{scenario}, repetition {repetition + 1}: B {fullReads} HTTP reads/{fullMs:F2} ms; C {reads} HTTP reads/{indexMs:F2} ms");
                }
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static GraphObject Object<T>(string id, string type, string version, T attributes) =>
        new(id, type, version, JsonSerializer.SerializeToElement(attributes));

    private static async Task<string[]> CheckAsync(IEnumerable<ProposalView> proposals, IGraphReader reader)
    {
        var affected = new List<string>();
        foreach (var proposal in proposals)
        {
            var context = new GraphReadContext("reviewer", proposal.Id);
            var freshness = await ProposalFreshness.CheckAsync(proposal, context, reader.GetObjectAsync, CancellationToken.None);
            if (freshness.State != "current") affected.Add(proposal.Id);
        }
        return affected.ToArray();
    }
}
