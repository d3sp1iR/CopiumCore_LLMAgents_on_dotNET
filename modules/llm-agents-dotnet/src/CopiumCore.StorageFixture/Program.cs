using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

var app = StorageFixtureApp.Build(args);
app.Run();

public static class StorageFixtureApp
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton<LocalStorage>();
        var app = builder.Build();
        app.Logger.LogWarning("Local Storage fixture uses synthetic data and is not a production metagraph service.");
        MapRoutes(app);
        return app;
    }

    private static void MapRoutes(WebApplication app)
    {
        app.MapGet("/health", (LocalStorage storage) => Results.Ok(new StorageHealth("Healthy", storage.Head, "CopiumCore.LocalFixture")));
        app.MapPost("/__fixture/reset", (LocalStorage storage) => { storage.Reset(); return Results.NoContent(); });
        app.MapGet("/api/v1/revisions/head", (LocalStorage storage) => Results.Ok(new StorageRevision(storage.Head, DateTimeOffset.UtcNow)));
        app.MapGet("/api/v1/elements/{id}", (string id, ulong? revision, LocalStorage storage) =>
{
            var element = storage.Get(id, revision ?? storage.Head);
            return element is null ? Results.NotFound() : Results.Ok(element);
        });
        app.MapPost("/api/v1/memory/items", (MemoryPutRequest request, LocalStorage storage) => Results.Ok(storage.PutMemory(request)));
        app.MapPost("/api/v1/memory/search", (MemorySearchRequest request, LocalStorage storage) => Results.Ok(storage.SearchMemory(request)));
        app.MapPost("/api/v1/query/structured", (StructuredQueryRequest request, LocalStorage storage) => Results.Ok(storage.Query(request)));
        app.MapPost("/api/v1/proposals", (CreateStorageProposal request, LocalStorage storage) => Results.Json(storage.Create(request), statusCode: 201));
        app.MapPost("/api/v1/proposals/{id}/decision", (string id, StorageProposalDecision decision, LocalStorage storage) =>
{
            var result = storage.Decide(id, decision);
            return result is null ? Results.Conflict() : Results.Ok(result);
        });
        app.MapGet("/api/v1/events/stream", (ulong sinceRevision, LocalStorage storage) => Results.Ok(storage.EventsSince(sinceRevision)));
    }
}

public sealed class LocalStorage
{
    private readonly object gate = new();
    private readonly Dictionary<string, SortedDictionary<ulong, StorageElement>> history = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StorageProposal> proposals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MemoryItemDto> memories = new(StringComparer.Ordinal);
    private readonly List<StorageEvent> events = [];
    private ulong nextMemory = 1;
    public ulong Head { get; private set; } = 42;

    public LocalStorage() => Reset();

    public void Reset()
    {
        lock (gate)
        {
            history.Clear(); proposals.Clear(); memories.Clear(); events.Clear();
            nextMemory = 1; Head = 42;
            AddElement(new("Atom#101", "Atom", "Application", 42, new Dictionary<string, TypedLiteral>
            {
                ["groupCode"] = Literal("string", JsonSerializer.SerializeToElement<string?>(null)),
                ["decisionId"] = Literal("gepRef", JsonSerializer.SerializeToElement("Atom#202"))
            }));
            AddElement(new("Atom#202", "Atom", "Decision", 42, new Dictionary<string, TypedLiteral>
            {
                ["groupCode"] = Literal("string", JsonSerializer.SerializeToElement("ИУ5-31Б")),
                ["approved"] = Literal("bool", JsonSerializer.SerializeToElement(true)),
                ["applicationId"] = Literal("gepRef", JsonSerializer.SerializeToElement("Atom#101"))
            }));
        }
    }

    public StorageElement? Get(string id, ulong revision)
    {
        lock (gate) return history.TryGetValue(id, out var snapshots) && snapshots.TryGetValue(revision, out var item) ? Clone(item) : null;
    }

    public MemoryItemDto PutMemory(MemoryPutRequest request)
    {
        lock (gate)
        {
            var id = $"memory-{nextMemory++}";
            var item = new MemoryItemDto(id, $"key-{id}", request.Scope, request.MemoryKind, request.Content,
                request.Tags, request.Source, request.Author, Head, DateTimeOffset.UtcNow, request.StructuredFact);
            memories[id] = item;
            return item;
        }
    }

    public IReadOnlyList<MemoryItemDto> SearchMemory(MemorySearchRequest request)
    {
        lock (gate) return memories.Values.Where(item => item.Scope == request.Scope &&
            (request.MemoryKind is null || item.MemoryKind == request.MemoryKind) &&
            (request.QueryText is null || item.Content.Contains(request.QueryText, StringComparison.OrdinalIgnoreCase)))
            .Take(request.Limit).ToArray();
    }

    public StructuredQueryResponse Query(StructuredQueryRequest request)
    {
        lock (gate)
        {
            var revision = request.Revision ?? Head;
            var elements = history.Values.Select(snapshots => snapshots.GetValueOrDefault(revision)).Where(item => item is not null).Cast<StorageElement>();
            if (request.ElementType is not null) elements = elements.Where(item => item.Type == request.ElementType);
            var found = elements.Take(request.Take).ToArray();
            return new StructuredQueryResponse(revision, found.LongLength, found);
        }
    }

    public StorageProposal Create(CreateStorageProposal request)
    {
        lock (gate)
        {
            var proposal = new StorageProposal($"proposal-{Guid.NewGuid():N}", "Pending", request.BaseRevision,
                request.Operations, AgentId: request.AgentId, Reason: request.Reason);
            proposals.Add(proposal.ProposalId, proposal);
            events.Add(new($"event-{events.Count + 1}", Head, "ProposalCreated", proposal.ProposalId, DateTimeOffset.UtcNow));
            return proposal;
        }
    }

    public StorageProposal? Decide(string id, StorageProposalDecision decision)
    {
        lock (gate)
        {
            if (!proposals.TryGetValue(id, out var proposal) || proposal.Status != "Pending") return null;
            if (!decision.Approve)
            {
                var rejected = proposal with { Status = "Rejected" };
                proposals[id] = rejected;
                return rejected;
            }
            if (proposal.BaseRevision != Head)
            {
                var conflicted = proposal with { Status = "Conflicted" };
                proposals[id] = conflicted;
                return conflicted;
            }
            var commitRevision = ++Head;
            foreach (var operation in proposal.Operations)
            {
                if (operation.OperationType != "UpdateElement" || operation.TargetId is null || operation.Payload is not { } payload) continue;
                if (!history.TryGetValue(operation.TargetId, out var snapshots) || !snapshots.TryGetValue(commitRevision - 1, out var target)) continue;
                var attributes = new Dictionary<string, TypedLiteral>(target.Attributes);
                if (payload.TryGetProperty("setAttributes", out var setAttributes))
                    foreach (var property in setAttributes.EnumerateObject())
                    {
                        var dataType = property.Value.GetProperty("dataType").GetString()!;
                        using var valueDocument = JsonDocument.Parse(property.Value.GetProperty("value").GetRawText());
                        attributes[property.Name] = new TypedLiteral(dataType, valueDocument.RootElement.Clone());
                    }
                var updated = target with { Revision = commitRevision, Attributes = attributes };
                AddElement(updated);
            }
            var committed = proposal with { Status = "Approved", CommittedRevision = commitRevision };
            proposals[id] = committed;
            events.Add(new($"event-{events.Count + 1}", commitRevision, "ProposalCommitted", id, DateTimeOffset.UtcNow,
                JsonSerializer.SerializeToElement(new { proposalId = id })));
            return committed;
        }
    }

    public IReadOnlyList<StorageEvent> EventsSince(ulong sinceRevision)
    {
        lock (gate) return events.Where(item => item.Revision >= sinceRevision).ToArray();
    }

    private void AddElement(StorageElement element)
    {
        if (!history.TryGetValue(element.Id, out var snapshots)) history[element.Id] = snapshots = [];
        snapshots[element.Revision] = Clone(element);
    }

    private static StorageElement Clone(StorageElement item) => item with { Attributes = new Dictionary<string, TypedLiteral>(item.Attributes) };
    private static TypedLiteral Literal(string type, JsonElement value) => new(type, value);
}
