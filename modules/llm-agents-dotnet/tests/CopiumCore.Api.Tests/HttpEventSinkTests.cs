using System.Net;
using System.Text.Json;
using CopiumCore.Api;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class HttpEventSinkTests
{
    [Fact]
    public async Task PublishesStableEventEnvelopeAndPropagatesFailure()
    {
        HttpRequestMessage? captured = null;
        using var http = new HttpClient(new Handler(request =>
        {
            captured = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = new StringContent(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())
            };
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }));
        var sink = new HttpEventSink(http, new Uri("http://bus/events"));
        await sink.PublishAsync(new("evt-1", "llm.proposal.created", "proposal-1", "{\"proposalId\":\"proposal-1\"}", 0, false), default);
        Assert.NotNull(captured);
        Assert.Equal("/events", captured!.RequestUri!.AbsolutePath);
        using var body = JsonDocument.Parse(await captured.Content!.ReadAsStringAsync());
        Assert.Equal("evt-1", body.RootElement.GetProperty("eventId").GetString());
        Assert.Equal("llm.proposal.created", body.RootElement.GetProperty("type").GetString());

        using var failedHttp = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new HttpEventSink(failedHttp, new Uri("http://bus/events"))
            .PublishAsync(new("evt-2", "type", "id", "{}", 0, false), default));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(callback(request));
    }
}
