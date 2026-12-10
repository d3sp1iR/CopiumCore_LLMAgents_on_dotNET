using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

internal static class FixtureStructuredQuery
{
    public static StructuredQueryResponse? Execute(StructuredQueryRequest request, ulong revision,
        IReadOnlyDictionary<string, StorageElement> elements)
    {
        if (request.Take < 1 || request.Skip < 0 ||
            request.Filters?.Any(filter => filter is null || filter.Operator != "eq" || filter.Value is null ||
                filter.Value.Value.ValueKind == JsonValueKind.Undefined) == true ||
            request.Traversals?.Any(step => step is null || step.MaxDepth is < 1 or > 2 ||
                step.Direction is not ("outbound" or "inbound" or "children" or "parents")) == true ||
            request.GroupByFields is { Count: > 0 } || request.Aggregates is { Count: > 0 } ||
            request.OrderBy is { Count: > 0 })
            return null;

        IEnumerable<StorageElement> selected = elements.Values.Where(item =>
            (request.ElementType is null || item.Type == request.ElementType) &&
            (request.Filters is null || request.Filters.All(filter => Matches(item, filter))));
        foreach (var step in request.Traversals ?? [])
            selected = Traverse(selected, step, elements);

        var full = selected.OrderBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var page = full.Skip(request.Skip).Take(Math.Min(request.Take, 50)).ToArray();
        if (request.SelectFields is not { Count: > 0 } fields)
            return new StructuredQueryResponse(revision, full.LongLength, Elements: page);

        var rows = page.Select(item => fields.Distinct(StringComparer.Ordinal)
            .Select(field => (Field: field, Literal: Read(item, field)))
            .Where(pair => pair.Literal is not null)
            .ToDictionary(pair => pair.Field, pair => pair.Literal!.Value, StringComparer.Ordinal))
            .ToArray();
        return new StructuredQueryResponse(revision, full.LongLength, Rows: rows);
    }

    private static bool Matches(StorageElement item, FilterClauseDto filter)
    {
        var actual = Read(item, filter.Field);
        return actual is not null &&
            (actual.DataType == filter.Value.DataType || (filter.Field == "id" && filter.Value.DataType == "gepRef")) &&
            JsonElement.DeepEquals(actual.Value, filter.Value.Value);
    }

    private static TypedLiteral? Read(StorageElement item, string field) => field switch
    {
        "id" => new("string", JsonSerializer.SerializeToElement(item.Id)),
        "type" => new("string", JsonSerializer.SerializeToElement(item.Type)),
        _ => item.Attributes.GetValueOrDefault(field)
    };

    private static StorageElement[] Traverse(IEnumerable<StorageElement> roots, TraversalStepDto step,
        IReadOnlyDictionary<string, StorageElement> elements)
    {
        var frontier = roots.ToArray();
        var seen = frontier.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var result = new List<StorageElement>();
        for (var depth = 0; depth < step.MaxDepth && frontier.Length != 0; depth++)
        {
            frontier = frontier.SelectMany(item => Neighbors(item, step, elements))
                .Where(seen.Add)
                .Select(id => elements.GetValueOrDefault(id))
                .OfType<StorageElement>().ToArray();
            result.AddRange(frontier.Where(item => step.TargetType is null || item.Type == step.TargetType));
        }
        return result.ToArray();
    }

    private static IEnumerable<string> Neighbors(StorageElement item, TraversalStepDto step,
        IReadOnlyDictionary<string, StorageElement> elements) => step.Direction switch
    {
        "children" => item.Children ?? [],
        "parents" => elements.Values.Where(parent => parent.Children?.Contains(item.Id) == true).Select(parent => parent.Id),
        "outbound" => (item.Links ?? []).Where(link => link.Active && link.Kind == step.LinkKind && link.FromId == item.Id).Select(link => link.ToId),
        "inbound" => (item.Links ?? []).Where(link => link.Active && link.Kind == step.LinkKind && link.ToId == item.Id).Select(link => link.FromId),
        _ => []
    };
}
