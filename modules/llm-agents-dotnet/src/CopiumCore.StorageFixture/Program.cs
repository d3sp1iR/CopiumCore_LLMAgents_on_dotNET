using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;

var app = StorageFixtureApp.Build(args);
app.Run();

public static class StorageFixtureApp
{
    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddSingleton(_ => new LocalStorage(builder.Configuration["StorageFixture:MemoryPath"],
            builder.Configuration["StorageFixture:GraphJournalPath"]));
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
        app.MapGet("/api/v1/elements/{id}", (string id, ulong? revision, bool? includeChildren, bool? includeLinks, LocalStorage storage) =>
        {
            var element = storage.Get(id, revision ?? storage.Head);
            return element is null ? Results.NotFound() : Results.Ok(element with
            {
                Children = includeChildren == true ? element.Children : null,
                Links = includeLinks == true ? element.Links : null
            });
        });
        app.MapPost("/api/v1/memory/items", (MemoryPutRequest request, LocalStorage storage) => Results.Ok(storage.PutMemory(request)));
        app.MapPost("/api/v1/memory/search", (MemorySearchRequest request, LocalStorage storage) => Results.Ok(storage.SearchMemory(request)));
        app.MapPost("/api/v1/query/structured", (StructuredQueryRequest request, LocalStorage storage) =>
            storage.Query(request) is { } result ? Results.Ok(result) : Results.UnprocessableEntity(new { code = "QUERY_INVALID" }));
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
    private readonly FixtureMemoryStore memory;
    private readonly FixtureGraphJournal journal;
    private readonly List<StorageEvent> events = [];
    public ulong Head { get; private set; } = 42;

    public LocalStorage(string? memoryPath = null, string? graphJournalPath = null)
    {
        memory = new FixtureMemoryStore(memoryPath);
        journal = new FixtureGraphJournal(graphJournalPath);
        SeedGraph();
        journal.Read(LoadEntry);
    }

    public void Reset()
    {
        lock (gate)
        {
            journal.Clear();
            memory.Clear();
            SeedGraph();
        }
    }

    private void SeedGraph()
    {
        history.Clear();
        proposals.Clear();
        events.Clear();
        Head = 42;
        var supportedBy = new StorageLink("supportedBy", "Atom#101", "Atom#202", true, Head);
        AddElement(new("MetaAtom#300", "MetaAtom", "Project", Head, [],
            Children: ["Atom#101"]));
        AddElement(new("Atom#101", "Atom", "Application", Head, new Dictionary<string, TypedLiteral>
        {
            ["groupCode"] = Literal("string", JsonSerializer.SerializeToElement<string?>(null)),
            ["decisionId"] = Literal("gepRef", JsonSerializer.SerializeToElement("Atom#202"))
        }, Links: [supportedBy]));
        AddElement(new("Atom#202", "Atom", "Decision", Head, new Dictionary<string, TypedLiteral>
        {
            ["groupCode"] = Literal("string", JsonSerializer.SerializeToElement("ИУ5-31Б")),
            ["approved"] = Literal("bool", JsonSerializer.SerializeToElement(true)),
            ["applicationId"] = Literal("gepRef", JsonSerializer.SerializeToElement("Atom#101"))
        }, Links: [supportedBy]));
    }

    public StorageElement? Get(string id, ulong revision)
    {
        lock (gate) return revision <= Head && history.TryGetValue(id, out var snapshots) &&
            AtRevision(snapshots, revision) is { } item ? Clone(item) : null;
    }

    public MemoryItemDto PutMemory(MemoryPutRequest request)
    {
        lock (gate) return memory.Put(request, Head);
    }

    public IReadOnlyList<MemoryItemDto> SearchMemory(MemorySearchRequest request)
    {
        lock (gate) return memory.Search(request);
    }

    public StructuredQueryResponse? Query(StructuredQueryRequest request)
    {
        lock (gate)
        {
            var revision = request.Revision ?? Head;
            if (revision > Head) return null;
            var snapshot = history.Values.Select(versions => AtRevision(versions, revision))
                .OfType<StorageElement>().ToDictionary(element => element.Id, StringComparer.Ordinal);
            return FixtureStructuredQuery.Execute(request, revision, snapshot);
        }
    }

    private static StorageElement? AtRevision(SortedDictionary<ulong, StorageElement> history, ulong revision) =>
        history.LastOrDefault(entry => entry.Key <= revision).Value;

    public StorageProposal Create(CreateStorageProposal request)
    {
        lock (gate)
        {
            var proposal = new StorageProposal($"proposal-{Guid.NewGuid():N}", "Pending", request.BaseRevision,
                request.Operations, AgentId: request.AgentId, Reason: request.Reason);
            return Append(proposal, new StorageEvent($"event-{events.Count + 1}", Head, "ProposalCreated",
                proposal.ProposalId, DateTimeOffset.UtcNow), []);
        }
    }

    public StorageProposal? Decide(string id, StorageProposalDecision decision)
    {
        lock (gate)
        {
            if (!proposals.TryGetValue(id, out var proposal) || proposal.Status != "Pending") return null;
            if (!decision.Approve)
            {
                return Append(proposal with { Status = "Rejected" }, null, []);
            }
            if (proposal.BaseRevision != Head)
            {
                var conflicted = proposal with { Status = "Conflicted" };
                proposals[id] = conflicted;
                return conflicted;
            }
            var commitRevision = Head + 1;
            var updates = new Dictionary<string, StorageElement>(StringComparer.Ordinal);
            foreach (var operation in proposal.Operations)
            {
                if (operation.OperationType != "UpdateElement" || operation.TargetId is null ||
                    operation.Payload is not { ValueKind: JsonValueKind.Object } payload ||
                    !payload.TryGetProperty("setAttributes", out var fields) ||
                    fields.ValueKind != JsonValueKind.Object ||
                    !history.TryGetValue(operation.TargetId, out var snapshots) ||
                    (updates.GetValueOrDefault(operation.TargetId) ?? AtRevision(snapshots, Head)) is not { } target)
                    return Conflict(proposal);

                var attributes = new Dictionary<string, TypedLiteral>(target.Attributes);
                foreach (var field in fields.EnumerateObject())
                {
                    if (field.Value.ValueKind != JsonValueKind.Object ||
                        !field.Value.TryGetProperty("dataType", out var dataType) || dataType.ValueKind != JsonValueKind.String ||
                        !field.Value.TryGetProperty("value", out var value))
                        return Conflict(proposal);
                    attributes[field.Name] = new TypedLiteral(dataType.GetString()!, value.Clone());
                }
                updates[operation.TargetId] = target with { Revision = commitRevision, Attributes = attributes };
            }

            if (updates.Count == 0) return Conflict(proposal);
            var committed = proposal with { Status = "Approved", CommittedRevision = commitRevision };
            var change = new StorageEvent($"event-{events.Count + 1}", commitRevision, "ProposalCommitted", id,
                DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(new { proposalId = id }));
            return Append(committed, change, updates.Values.ToArray());
        }
    }

    private StorageProposal Conflict(StorageProposal proposal)
    {
        return Append(proposal with { Status = "Conflicted" }, null, []);
    }

    private StorageProposal Append(StorageProposal proposal, StorageEvent? change, StorageElement[] updates)
    {
        var entry = new GraphJournalEntry(proposal, change, updates);
        journal.Append(entry);
        LoadEntry(entry);
        return proposal;
    }

    private void LoadEntry(GraphJournalEntry entry)
    {
        foreach (var item in entry.Updates) AddElement(item);
        if (entry.Proposal.CommittedRevision is { } revision) Head = Math.Max(Head, revision);
        proposals[entry.Proposal.ProposalId] = entry.Proposal;
        if (entry.Event is not null) events.Add(entry.Event);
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
