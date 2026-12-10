using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Api;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class ProposalAccessRestartTests
{
    [Fact]
    public async Task OwnerReviewerAndForeignUserRemainIsolatedAcrossRestartAndReplay()
    {
        var database = Path.Combine(Path.GetTempPath(), $"proposal-acl-{Guid.NewGuid():N}.db");
        try
        {
            await using (var seed = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"]))
            {
                var store = seed.Services.GetRequiredService<IReviewStore>();
                var source = new SourceRef("doc-test", "1", "groupCode");
                await store.SaveAsync(new ProposalView("p-owner", "run-owner", "pendingReview", "target", "groupCode",
                    JsonSerializer.SerializeToElement<object?>(null), JsonSerializer.SerializeToElement("value"), "test", [source], OwnerId: "alice"));
            }
            await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={database}"]);
            app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
            var baseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            using var alice = Client(baseAddress, "alice", "operator");
            using var bob = Client(baseAddress, "bob", "operator");
            using var reviewer = Client(baseAddress, "reviewer-1", "reviewer");
            Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync("/api/llm/v1/proposals/p-owner")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/llm/v1/proposals/p-owner")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/llm/v1/proposals/p-owner/audit")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/llm/v1/proposals/p-owner/staleness")).StatusCode);
            var visible = await bob.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/by-source/doc-test");
            Assert.Empty(visible.GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.Forbidden, (await Decision(alice, "reject", "owner-key")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Decision(bob, "reject", "foreign-key")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Decision(reviewer, "reject", "review-key")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Decision(reviewer, "reject", "review-key")).StatusCode);
            Assert.Equal("rejected", (await alice.GetFromJsonAsync<JsonElement>("/api/llm/v1/proposals/p-owner")).GetProperty("status").GetString());
        }
        finally { if (File.Exists(database)) File.Delete(database); }
    }

    private static HttpClient Client(Uri address, string user, string role)
    {
        var client = new HttpClient { BaseAddress = address };
        client.DefaultRequestHeaders.Add("X-User-Id", user); client.DefaultRequestHeaders.Add("X-Role", role);
        return client;
    }

    private static Task<HttpResponseMessage> Decision(HttpClient client, string action, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/llm/v1/proposals/p-owner/{action}");
        request.Headers.TryAddWithoutValidation("If-Match", "1"); request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }
}
