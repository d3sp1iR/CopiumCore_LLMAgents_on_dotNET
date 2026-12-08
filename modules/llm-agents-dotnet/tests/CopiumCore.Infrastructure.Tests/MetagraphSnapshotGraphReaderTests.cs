using System.Net;
using System.Text.Json;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class MetagraphSnapshotGraphReaderTests
{
    [Fact]
    public async Task ReadsHeadOnceAndPassesSameRevisionToEveryElementRead()
    {
        var requests = new List<Uri>();
        using var http = new HttpClient(new Handler(request =>
        {
            requests.Add(request.RequestUri!);
            if (request.RequestUri!.AbsolutePath == "/api/v1/revisions/head")
                return Json("{\"revision\":42,\"committedAtUtc\":\"2026-12-08T00:00:00Z\"}");
            return Json("{\"id\":\"Atom#101\",\"kind\":\"Atom\",\"type\":\"Task\",\"revision\":41,\"attributes\":{\"status\":{\"dataType\":\"string\",\"value\":\"open\"}}}");
        })) { BaseAddress = new Uri("http://storage/") };
        var reader = new MetagraphSnapshotGraphReader(new MetagraphStorageClient(http));

        var snapshot = await reader.BeginSnapshotAsync();
        var first = await reader.GetObjectAsync("Atom#101", snapshot, new("user", "correlation"), default);
        var second = await reader.GetObjectAsync("Atom#102", snapshot, new("user", "correlation"), default);

        Assert.Equal(42UL, snapshot.Revision);
        Assert.Equal("open", first!.Attributes.GetProperty("status").GetString());
        Assert.Equal(3, requests.Count);
        Assert.All(requests.Skip(1), uri => Assert.Contains("revision=42", uri.Query));
    }

    [Fact]
    public async Task MapsNotFoundToNull()
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)))
        { BaseAddress = new Uri("http://storage/") };
        var reader = new MetagraphSnapshotGraphReader(new MetagraphStorageClient(http));
        var result = await reader.GetObjectAsync("missing", new(1), new("user", "correlation"), default);
        Assert.Null(result);
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    { Content = new StringContent(value, System.Text.Encoding.UTF8, "application/json") };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(callback(request));
    }
}
