using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;

namespace CopiumCore.AgentRuntime;

internal sealed record GraphFragment(ulong? Revision, IReadOnlyList<StorageElement> Elements,
    IReadOnlyList<StorageLink> Links, bool Truncated);

internal sealed class MetagraphReadTools(MetagraphStorageClient storage, ulong? revision, Action<GraphObject> remember)
{
    internal static readonly ActivitySource Activities = new("CopiumCore.AgentTools");

    [Description("Read a bounded fragment through metagraph containment. Use the exact root ID and a maximum depth of zero to two.")]
    public async Task<GraphFragment> GetFragmentAsync(string rootId, int maxDepth, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootId);
        if (maxDepth is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(maxDepth));
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit));
        using var activity = Start("getFragment", revision);
        var pending = new Queue<(string Id, int Depth)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var elements = new List<StorageElement>();
        pending.Enqueue((rootId, 0));
        var bytes = 0;
        var truncated = false;
        while (pending.Count != 0 && elements.Count < limit)
        {
            var (id, depth) = pending.Dequeue();
            var element = await GetAsync(id, cancellationToken);
            if (element is null) continue;
            bytes += JsonSerializer.SerializeToUtf8Bytes(element).Length;
            if (bytes > 30 * 1024)
            {
                truncated = true;
                break;
            }

            elements.Add(element);
            if (depth < maxDepth)
                foreach (var child in element.Children ?? [])
                    if (seen.Add(child))
                        pending.Enqueue((child, depth + 1));
        }

        foreach (var element in elements) Remember(element);
        var ids = elements.Select(element => element.Id).ToHashSet(StringComparer.Ordinal);
        var links = elements.SelectMany(element => element.Links ?? [])
            .Where(link => link.Active && ids.Contains(link.FromId) && ids.Contains(link.ToId)).Distinct().ToArray();
        activity?.SetTag("copiumcore.tool.results", elements.Count);
        return new GraphFragment(revision, elements.Select(element => element with { Links = null }).ToArray(), links,
            truncated || pending.Count != 0);
    }

    [Description("Find objects connected by one active directional metagraph link. Direction must be outbound or inbound.")]
    public async Task<StructuredQueryResponse> FindRelatedAsync(string objectId, string linkKind, string direction,
        int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(linkKind);
        if (direction is not ("outbound" or "inbound")) throw new ArgumentOutOfRangeException(nameof(direction));
        if (limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit));
        using var activity = Start("findRelated", revision);
        var id = new TypedLiteral("gepRef", JsonSerializer.SerializeToElement(objectId));
        var query = new StructuredQueryRequest(Filters: [new FilterClauseDto("id", "eq", id)],
            Traversals: [new TraversalStepDto(direction, linkKind)], Take: limit, Revision: revision);
        var result = await storage.ExecuteStructuredQueryAsync(query, cancellationToken);
        var selected = new List<StorageElement>();
        var bytes = 0;
        foreach (var element in result.Elements ?? [])
        {
            bytes += JsonSerializer.SerializeToUtf8Bytes(element).Length;
            if (bytes > 30 * 1024) break;
            selected.Add(element);
            Remember(element);
        }
        activity?.SetTag("copiumcore.tool.results", selected.Count);
        return result with { Elements = selected };
    }

    internal static Activity? Start(string tool, ulong? revision = null)
    {
        var activity = Activities.StartActivity("CopiumCore.tool", ActivityKind.Internal);
        activity?.SetTag("copiumcore.tool.name", tool);
        if (revision is not null) activity?.SetTag("copiumcore.snapshot.revision", revision.Value.ToString());
        return activity;
    }

    private async Task<StorageElement?> GetAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            return await storage.GetElementAsync(id, revision, includeChildren: true, includeLinks: true, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private void Remember(StorageElement item)
    {
        var values = item.Attributes.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
        remember(new GraphObject(item.Id, item.Type, item.Revision.ToString(), JsonSerializer.SerializeToElement(values)));
    }
}
