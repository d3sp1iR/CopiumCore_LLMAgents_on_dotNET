using System.Text.Json;

namespace CopiumCore.Infrastructure.Metagraph;

public sealed record FilterClauseDto(string Field, string Operator, TypedLiteral Value);
public sealed record TraversalStepDto(string Direction, string LinkKind, string? TargetType = null, int MaxDepth = 1);
public sealed record SortClauseDto(string Field, bool Descending = false);
public sealed record AggregateClauseDto(string Function, string Alias, string? Field = null);

public sealed record StructuredQueryRequest(
    string? ElementType = null,
    IReadOnlyList<FilterClauseDto>? Filters = null,
    IReadOnlyList<TraversalStepDto>? Traversals = null,
    IReadOnlyList<string>? SelectFields = null,
    IReadOnlyList<string>? GroupByFields = null,
    IReadOnlyList<AggregateClauseDto>? Aggregates = null,
    IReadOnlyList<SortClauseDto>? OrderBy = null,
    int Skip = 0,
    int Take = 100,
    ulong? Revision = null);

public sealed record StructuredQueryResponse(
    ulong Revision,
    long TotalCount,
    IReadOnlyList<StorageElement>? Elements = null,
    IReadOnlyList<Dictionary<string, JsonElement>>? Rows = null,
    Dictionary<string, string>? ColumnTypes = null);

public sealed record MemoryScopeDto(string AgentId, string? UserId = null, string? SessionId = null, string? TaskId = null);
public sealed record MemoryPutRequest(
    MemoryScopeDto Scope,
    string MemoryKind,
    string Content,
    string? Key = null,
    Dictionary<string, TypedLiteral>? StructuredFact = null,
    IReadOnlyList<string>? Tags = null,
    string? Source = null,
    string? Author = null);

public sealed record MemorySearchRequest(
    MemoryScopeDto Scope,
    string? MemoryKind = null,
    string? QueryText = null,
    IReadOnlyList<string>? Tags = null,
    int Limit = 20,
    ulong? Revision = null);

public sealed record MemoryItemDto(
    string Id,
    string KeyId,
    MemoryScopeDto Scope,
    string MemoryKind,
    string Content,
    IReadOnlyList<string>? Tags,
    string? Source,
    string? Author,
    ulong Revision,
    DateTimeOffset CreatedAtUtc,
    Dictionary<string, TypedLiteral>? StructuredFact = null);
