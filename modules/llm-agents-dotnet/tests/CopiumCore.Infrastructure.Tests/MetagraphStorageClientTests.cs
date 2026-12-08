using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class MetagraphStorageClientTests
{
    [Fact]
    public async Task RealHttpPreservesPathsRevisionsAndProposalPayload()
    {
        using var listener = StartListener(out var address);
        using var http = new HttpClient { BaseAddress = address };
        var client = new MetagraphStorageClient(http);
        var server = Task.Run(async () =>
        {
            var head = await listener.GetContextAsync();
            Assert.Equal("/api/v1/revisions/head", head.Request.RawUrl);
            await Reply(head, 200, "{\"revision\":18446744073709551615,\"committedAtUtc\":\"2026-01-01T00:00:00Z\"}");
            var element = await listener.GetContextAsync();
            Assert.Contains("Atom%23101", element.Request.RawUrl!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("revision=18446744073709551615", element.Request.RawUrl!);
            await Reply(element, 200, "{\"id\":18446744073709551615,\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":18446744073709551615,\"attributes\":{\"x\":{\"dataType\":\"string\",\"value\":\"hello\"}}}");
            var create = await listener.GetContextAsync();
            using var body = await JsonDocument.ParseAsync(create.Request.InputStream);
            Assert.Equal(ulong.MaxValue, body.RootElement.GetProperty("baseRevision").GetUInt64());
            Assert.Equal("string", body.RootElement.GetProperty("operations")[0].GetProperty("payload").GetProperty("setAttributes").GetProperty("x").GetProperty("dataType").GetString());
            await Reply(create, 201, "{\"proposalId\":\"p#1\",\"status\":\"Pending\",\"baseRevision\":18446744073709551615,\"operations\":[]}");
            var decision = await listener.GetContextAsync();
            Assert.Contains("p%231/decision", decision.Request.RawUrl!, StringComparison.OrdinalIgnoreCase);
            await Reply(decision, 409, "conflict");
        });
        var revision = await client.GetHeadRevisionAsync();
        var element = await client.GetElementAsync("Atom#101", revision.Revision);
        Assert.Equal(ulong.MaxValue.ToString(), element.Id);
        Assert.Equal("hello", element.Attributes["x"].Value.GetString());
        using var payload = JsonDocument.Parse("{\"setAttributes\":{\"x\":{\"dataType\":\"string\",\"value\":\"hello\"}}}");
        var proposal = await client.CreateProposalAsync(new("agent", revision.Revision, "reason", [new("UpdateElement", "Atom#101", payload.RootElement)]));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.DecideProposalAsync(proposal.ProposalId, new(true, "reviewer")));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        await server;
    }

    [Fact]
    public async Task RejectsOversizedResponse()
    {
        using var listener = StartListener(out var address);
        using var http = new HttpClient { BaseAddress = address };
        var server = Task.Run(async () => await Reply(await listener.GetContextAsync(), 200, new string('x', 100)));
        await Assert.ThrowsAsync<InvalidDataException>(() => new MetagraphStorageClient(http, 10).GetHealthAsync());
        await server;
    }

    [Fact]
    public async Task NumericChildrenAndLinksPreserveUnsignedIds()
    {
        using var http = ClientReturning(HttpStatusCode.OK, "{\"id\":1,\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":1,\"attributes\":{},\"children\":[\"Atom#2\",18446744073709551615],\"links\":[{\"kind\":\"Edge\",\"fromId\":0,\"toId\":18446744073709551615,\"active\":true,\"revision\":1}]}");
        var element = await new MetagraphStorageClient(http).GetElementAsync("1");
        Assert.Equal(new[] { "Atom#2", "18446744073709551615" }, element.Children);
        Assert.Equal("18446744073709551615", element.Links![0].ToId);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("18446744073709551616")]
    [InlineData("1.5")]
    [InlineData("null")]
    public async Task RejectsInvalidChildIds(string id)
    {
        using var http = ClientReturning(HttpStatusCode.OK, "{\"id\":\"a\",\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":1,\"attributes\":{},\"children\":[" + id + "]}");
        await Assert.ThrowsAsync<JsonException>(() => new MetagraphStorageClient(http).GetElementAsync("a"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task PreservesStatusAndDoesNotRetryWrites(HttpStatusCode status)
    {
        var calls = 0;
        using var http = new HttpClient(new StubHandler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(status)); })) { BaseAddress = new Uri("http://localhost") };
        var client = new MetagraphStorageClient(http);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.CreateProposalAsync(new("agent", 1, "reason", [new("UpdateElement")])));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TimeoutAndCancellationCoverResponseBody()
    {
        using var listener = StartListener(out var address);
        using var http = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromMilliseconds(200) };
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.SendChunked = true;
            await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("{"));
            await context.Response.OutputStream.FlushAsync();
            return context;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MetagraphStorageClient(http).GetHealthAsync());
        try { (await server).Response.Abort(); } catch (HttpListenerException) { }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new MetagraphStorageClient(http).GetHealthAsync(cancellation.Token));
    }

    [Fact]
    public async Task StructuredQueryAndMemoryPortsUseVerifiedRoutesAndTypedPayloads()
    {
        using var listener = StartListener(out var address);
        using var http = new HttpClient { BaseAddress = address };
        var client = new MetagraphStorageClient(http);
        var server = Task.Run(async () =>
        {
            var query = await listener.GetContextAsync();
            Assert.Equal("/api/v1/query/structured", query.Request.RawUrl);
            using (var body = await JsonDocument.ParseAsync(query.Request.InputStream))
            {
                Assert.Equal(ulong.MaxValue, body.RootElement.GetProperty("revision").GetUInt64());
                Assert.Equal("int64", body.RootElement.GetProperty("filters")[0].GetProperty("value").GetProperty("dataType").GetString());
                Assert.Equal(ulong.MaxValue, body.RootElement.GetProperty("filters")[0].GetProperty("value").GetProperty("value").GetUInt64());
            }
            await Reply(query, 200, "{\"revision\":18446744073709551615,\"totalCount\":1,\"elements\":[],\"rows\":[]}");

            var put = await listener.GetContextAsync();
            Assert.Equal("/api/v1/memory/items", put.Request.RawUrl);
            using (var body = await JsonDocument.ParseAsync(put.Request.InputStream))
                Assert.Equal("string", body.RootElement.GetProperty("structuredFact").GetProperty("answer").GetProperty("dataType").GetString());
            await Reply(put, 200, "{\"id\":\"m1\",\"keyId\":\"k1\",\"scope\":{\"agentId\":\"agent\"},\"memoryKind\":\"Semantic\",\"content\":\"hello\",\"revision\":18446744073709551615,\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}");

            var search = await listener.GetContextAsync();
            Assert.Equal("/api/v1/memory/search", search.Request.RawUrl);
            await Reply(search, 200, "[{\"id\":\"m1\",\"keyId\":\"k1\",\"scope\":{\"agentId\":\"agent\"},\"memoryKind\":\"Semantic\",\"content\":\"hello\",\"revision\":18446744073709551615,\"createdAtUtc\":\"2026-01-01T00:00:00Z\"}]");
        });

        var result = await client.ExecuteStructuredQueryAsync(new(Revision: ulong.MaxValue,
            Filters: [new("score", "eq", new("int64", JsonDocument.Parse("18446744073709551615").RootElement))]));
        Assert.Equal(ulong.MaxValue, result.Revision);
        var item = await client.PutMemoryItemAsync(new(new("agent"), "Semantic", "hello",
            StructuredFact: new() { ["answer"] = new("string", JsonDocument.Parse("\"yes\"").RootElement) }));
        Assert.Equal(ulong.MaxValue, item.Revision);
        var items = await client.SearchMemoryAsync(new(new("agent")));
        Assert.Single(items);
        await server;
    }

    [Fact]
    public void RejectsInvalidInputBeforeSending()
    {
        using var http = ClientReturning(HttpStatusCode.OK, "{}");
        var client = new MetagraphStorageClient(http);
        Assert.Throws<ArgumentException>(() => { _ = client.GetElementAsync(".."); });
        Assert.Throws<ArgumentException>(() => { _ = client.DecideProposalAsync(".", new(true, "reviewer")); });
        Assert.Throws<ArgumentException>(() => { _ = client.CreateProposalAsync(new("agent", 0, "reason", [])); });
        Assert.Throws<ArgumentException>(() => { _ = client.CreateProposalAsync(new("agent", 0, "reason", [new("invalid")])); });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MetagraphStorageClient(http, 0));
    }

    private static HttpClient ClientReturning(HttpStatusCode status, string body) =>
        new(new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) }))) { BaseAddress = new Uri("http://localhost") };

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private static HttpListener StartListener(out Uri address)
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        address = new Uri($"http://127.0.0.1:{port}/");
        var listener = new HttpListener();
        listener.Prefixes.Add(address.ToString());
        listener.Start();
        return listener;
    }

    private static async Task Reply(HttpListenerContext context, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }
}
