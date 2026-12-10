using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class MemoryScopePolicyTests
{
    [Fact]
    public async Task SemanticWriteRequiresReviewerAndForeignScopeIsHidden()
    {
        var handler = new CapturingStorage();
        using var upstream = new HttpClient(handler) { BaseAddress = new Uri("http://storage-fixture") };
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--Metagraph:BaseUrl=http://storage-fixture"],
            services => services.AddSingleton(new MetagraphStorageClient(upstream)));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var fact = new MemoryPutRequest(new MemoryScopeDto("agent-1", "user-a"), "Semantic", "The approved group",
            Source: "doc-9@3.groupCode", Author: "untrusted author");

        using (var denied = await SendAsync(client, "/api/llm/v1/storage/memory", "user-a", "operator", fact))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var saved = await SendAsync(client, "/api/llm/v1/storage/memory", "user-a", "reviewer", fact))
            saved.EnsureSuccessStatusCode();

        Assert.Equal("user-a", handler.LastPut?.Author);
        Assert.Equal("user-a", handler.LastPut?.Scope.UserId);
        Assert.Equal(fact.Source, handler.LastPut?.Source);

        var query = new MemorySearchRequest(fact.Scope, "Semantic");
        using (var denied = await SendAsync(client, "/api/llm/v1/storage/memory/search", "user-b", "operator", query))
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using (var allowed = await SendAsync(client, "/api/llm/v1/storage/memory/search", "user-a", "operator", query))
            allowed.EnsureSuccessStatusCode();
        Assert.Equal(1, handler.SearchCalls);
    }

    [Fact]
    public async Task EpisodicAndSemanticRoundTripRemainIsolatedByOwner()
    {
        var handler = new CapturingStorage();
        using var upstream = new HttpClient(handler) { BaseAddress = new Uri("http://storage-fixture") };
        await using var app = ApiApp.Build(["--CopiumCore:Demo=true", "--Metagraph:BaseUrl=http://storage-fixture"], services => services.AddSingleton(new MetagraphStorageClient(upstream)));
        app.Urls.Add("http://127.0.0.1:0"); await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var episodicScope = new MemoryScopeDto("agent-1", "alice", "session-1", "task-1");
        var semanticScope = new MemoryScopeDto("agent-1", "alice");
        using var episode = await SendAsync(client, "/api/llm/v1/storage/memory", "alice", "operator", new MemoryPutRequest(episodicScope, "Episodic", "episode"));
        using var fact = await SendAsync(client, "/api/llm/v1/storage/memory", "alice", "reviewer", new MemoryPutRequest(semanticScope, "Semantic", "fact", Source: "doc-9@3"));
        episode.EnsureSuccessStatusCode(); fact.EnsureSuccessStatusCode();
        using var episodicSearch = await SendAsync(client, "/api/llm/v1/storage/memory/search", "alice", "operator", new MemorySearchRequest(episodicScope, "Episodic"));
        using var semanticSearch = await SendAsync(client, "/api/llm/v1/storage/memory/search", "alice", "operator", new MemorySearchRequest(semanticScope, "Semantic"));
        Assert.Single((await episodicSearch.Content.ReadFromJsonAsync<MemoryItemDto[]>())!);
        Assert.Single((await semanticSearch.Content.ReadFromJsonAsync<MemoryItemDto[]>())!);
        using var foreign = await SendAsync(client, "/api/llm/v1/storage/memory/search", "bob", "operator", new MemorySearchRequest(semanticScope, "Semantic"));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendAsync<T>(HttpClient client, string path, string user, string role, T payload)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("X-User-Id", user);
        request.Headers.Add("X-Role", role);
        return await client.SendAsync(request);
    }

    private sealed class CapturingStorage : HttpMessageHandler
    {
        public MemoryPutRequest? LastPut { get; private set; }
        public int SearchCalls { get; private set; }
        private readonly List<MemoryItemDto> items = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            if (request.RequestUri!.AbsolutePath.EndsWith("/items", StringComparison.Ordinal))
            {
                var fact = (await request.Content!.ReadFromJsonAsync<MemoryPutRequest>(options, cancellationToken))!;
                LastPut = fact;
                var stored = new MemoryItemDto($"memory-{items.Count + 1}", "key-1", fact.Scope, fact.MemoryKind, fact.Content,
                    fact.Tags, fact.Source, fact.Author, 42, DateTimeOffset.UtcNow);
                items.Add(stored);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(stored) };
            }

            SearchCalls++;
            var search = (await request.Content!.ReadFromJsonAsync<MemorySearchRequest>(options, cancellationToken))!;
            var found = items.Where(item => item.Scope == search.Scope && (search.MemoryKind is null || item.MemoryKind == search.MemoryKind)).ToArray();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(found) };
        }
    }
}
