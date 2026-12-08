using System.Text.Json;
using CopiumCore.Application.Graph;

namespace CopiumCore.Infrastructure.Metagraph;

public sealed class MetagraphSnapshotGraphReader(MetagraphStorageClient storage) : ISnapshotGraphReader
{
    public async Task<GraphSnapshot> BeginSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var head = await storage.GetHeadRevisionAsync(cancellationToken);
        return new GraphSnapshot(head.Revision);
    }

    public async Task<GraphObject?> GetObjectAsync(string objectId, GraphSnapshot snapshot,
        GraphReadContext context, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectId);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(context);
        StorageElement element;
        try
        {
            element = await storage.GetElementAsync(objectId, snapshot.Revision, includeChildren: false,
                includeLinks: true, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        var attributes = element.Attributes.ToDictionary(
            item => item.Key,
            item => item.Value.Value,
            StringComparer.Ordinal);
        var json = JsonSerializer.SerializeToElement(attributes);
        return new GraphObject(element.Id, element.Type, element.Revision.ToString(), json);
    }
}
