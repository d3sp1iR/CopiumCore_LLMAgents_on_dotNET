using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

internal sealed class FixtureMemoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string? path;
    private List<Entry> entries;

    public FixtureMemoryStore(string? path)
    {
        this.path = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        entries = this.path is not null && File.Exists(this.path)
            ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllBytes(this.path), JsonOptions) ?? []
            : [];
    }

    public void Clear() => Save([]);

    public MemoryItemDto Put(MemoryPutRequest request, ulong revision)
    {
        var existing = request.Key is null ? null : entries.Find(entry =>
            entry.RequestKey == request.Key && entry.Item.Scope == request.Scope &&
            entry.Item.MemoryKind == request.MemoryKind);
        if (existing is not null)
            return existing.Item;

        var id = Guid.NewGuid().ToString("N");
        var item = new MemoryItemDto($"memory-{id}", $"key-{id}", request.Scope,
            request.MemoryKind, request.Content, request.Tags, request.Source, request.Author,
            revision, DateTimeOffset.UtcNow, request.StructuredFact);
        Save([.. entries, new Entry(request.Key, item)]);
        return item;
    }

    public IReadOnlyList<MemoryItemDto> Search(MemorySearchRequest request)
    {
        var terms = request.QueryText?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        return entries.Select(entry => entry.Item)
            .Where(item => item.Scope == request.Scope &&
                (request.MemoryKind is null || item.MemoryKind == request.MemoryKind) &&
                (request.Revision is null || item.Revision <= request.Revision) &&
                (request.Tags is null || request.Tags.All(tag => item.Tags?.Contains(tag, StringComparer.Ordinal) == true)))
            .Select(item => new
            {
                Item = item,
                Exact = request.QueryText is { Length: > 0 } text &&
                    (item.Id.Equals(text, StringComparison.OrdinalIgnoreCase) ||
                     item.KeyId.Equals(text, StringComparison.OrdinalIgnoreCase)),
                Matches = terms.Count(term => item.Content.Contains(term, StringComparison.OrdinalIgnoreCase))
            })
            .Where(candidate => terms.Length == 0 || candidate.Exact || candidate.Matches != 0)
            .OrderByDescending(candidate => candidate.Exact)
            .ThenByDescending(candidate => candidate.Matches)
            .ThenByDescending(candidate => candidate.Item.CreatedAtUtc)
            .ThenBy(candidate => candidate.Item.Id, StringComparer.Ordinal)
            .Take(Math.Clamp(request.Limit, 0, 50))
            .Select(candidate => candidate.Item)
            .ToArray();
    }

    private void Save(List<Entry> replacement)
    {
        if (path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(replacement, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        entries = replacement;
    }

    private sealed record Entry(string? RequestKey, MemoryItemDto Item);
}
