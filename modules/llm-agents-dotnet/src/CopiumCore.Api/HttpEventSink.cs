using System.Net.Http.Json;

namespace CopiumCore.Api;

public sealed class HttpEventSink(HttpClient client, Uri endpoint) : IEventSink
{
    public async Task PublishAsync(OutboxEvent eventItem, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                eventId = eventItem.EventId,
                type = eventItem.Type,
                aggregateId = eventItem.AggregateId,
                payload = eventItem.Payload
            })
        };
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
