using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics;

namespace CopiumCore.Infrastructure.Metagraph;

public sealed class MetagraphStorageClient
{
    private static readonly ActivitySource ActivitySource = new("CopiumCore.MetagraphStorage");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly HttpClient client;
    private readonly int maxResponseBytes;

    public MetagraphStorageClient(HttpClient client, int maxResponseBytes = 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        this.client = client;
        this.maxResponseBytes = maxResponseBytes;
    }

    public Task<StorageHealth> GetHealthAsync(CancellationToken cancellationToken = default) =>
        SendAsync<StorageHealth>(new HttpRequestMessage(HttpMethod.Get, "/health"), cancellationToken);

    public Task<StorageRevision> GetHeadRevisionAsync(CancellationToken cancellationToken = default) =>
        SendAsync<StorageRevision>(new HttpRequestMessage(HttpMethod.Get, "/api/v1/revisions/head"), cancellationToken);

    public Task<StorageElement> GetElementAsync(string id, ulong? revision = null, bool includeChildren = true,
        bool includeLinks = false, CancellationToken cancellationToken = default)
    {
        ValidatePathSegment(id, nameof(id));
        var query = $"?includeChildren={includeChildren.ToString().ToLowerInvariant()}&includeLinks={includeLinks.ToString().ToLowerInvariant()}";
        if (revision.HasValue) query += "&revision=" + revision.Value.ToString(CultureInfo.InvariantCulture);
        return SendAsync<StorageElement>(new HttpRequestMessage(HttpMethod.Get, "/api/v1/elements/" + Uri.EscapeDataString(id) + query), cancellationToken);
    }

    public Task<StorageProposal> CreateProposalAsync(CreateStorageProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(proposal.AgentId);
        ArgumentNullException.ThrowIfNull(proposal.Reason);
        ArgumentNullException.ThrowIfNull(proposal.Operations);
        if (proposal.Operations.Count == 0) throw new ArgumentException("At least one operation is required.", nameof(proposal));
        foreach (var operation in proposal.Operations)
        {
            if (operation is null || operation.OperationType is not ("CreateElement" or "UpdateElement" or "MutateLink" or "InternKey"))
                throw new ArgumentException("An operation has an invalid operation type.", nameof(proposal));
            if (operation.Payload is { ValueKind: not JsonValueKind.Object })
                throw new ArgumentException("An operation payload must be a JSON object.", nameof(proposal));
        }
        return SendAsync<StorageProposal>(new HttpRequestMessage(HttpMethod.Post, "/api/v1/proposals")
        { Content = JsonContent.Create(proposal, options: JsonOptions) }, cancellationToken);
    }

    public Task<StorageProposal> DecideProposalAsync(string proposalId, StorageProposalDecision decision, CancellationToken cancellationToken = default)
    {
        ValidatePathSegment(proposalId, nameof(proposalId));
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(decision.Reviewer);
        return SendAsync<StorageProposal>(new HttpRequestMessage(HttpMethod.Post, "/api/v1/proposals/" + Uri.EscapeDataString(proposalId) + "/decision")
        { Content = JsonContent.Create(decision, options: JsonOptions) }, cancellationToken);
    }

    public Task<IReadOnlyList<StorageEvent>> GetEventsAsync(ulong sinceRevision, CancellationToken cancellationToken = default)
    {
        var path = "/api/v1/events/stream?sinceRevision=" + sinceRevision.ToString(CultureInfo.InvariantCulture);
        return SendAsync<IReadOnlyList<StorageEvent>>(new HttpRequestMessage(HttpMethod.Get, path), cancellationToken);
    }

    public Task<StructuredQueryResponse> ExecuteStructuredQueryAsync(StructuredQueryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateQuery(request);
        return SendAsync<StructuredQueryResponse>(PostJson("/api/v1/query/structured", request), cancellationToken);
    }

    public Task<MemoryItemDto> PutMemoryItemAsync(MemoryPutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMemoryScope(request.Scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.MemoryKind);
        ArgumentNullException.ThrowIfNull(request.Content);
        return SendAsync<MemoryItemDto>(PostJson("/api/v1/memory/items", request), cancellationToken);
    }

    public Task<IReadOnlyList<MemoryItemDto>> SearchMemoryAsync(MemorySearchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMemoryScope(request.Scope);
        if (request.Limit < 1) throw new ArgumentOutOfRangeException(nameof(request), "Limit must be positive.");
        return SendAsync<IReadOnlyList<MemoryItemDto>>(PostJson("/api/v1/memory/search", request), cancellationToken);
    }

    private static HttpRequestMessage PostJson<T>(string path, T value) =>
        new(HttpMethod.Post, path) { Content = JsonContent.Create(value, options: JsonOptions) };

    private static void ValidateQuery(StructuredQueryRequest request)
    {
        if (request.Skip < 0) throw new ArgumentOutOfRangeException(nameof(request), "Skip cannot be negative.");
        if (request.Take < 1) throw new ArgumentOutOfRangeException(nameof(request), "Take must be positive.");
        if (request.Filters is not null)
            foreach (var filter in request.Filters)
            {
                ArgumentNullException.ThrowIfNull(filter);
                ArgumentException.ThrowIfNullOrWhiteSpace(filter.Field);
                ArgumentException.ThrowIfNullOrWhiteSpace(filter.Operator);
            }
    }

    private static void ValidateMemoryScope(MemoryScopeDto scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.AgentId);
    }

    private static void ValidatePathSegment(string value, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value is "." or "..") throw new ArgumentException("Dot segments are not valid identifiers.", name);
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("MetagraphStorage.http", ActivityKind.Client);
        activity?.SetTag("http.request.method", request.Method.Method);
        activity?.SetTag("url.path", request.RequestUri?.IsAbsoluteUri == true ? request.RequestUri.AbsolutePath : request.RequestUri?.ToString());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (client.Timeout != Timeout.InfiniteTimeSpan) timeout.CancelAfter(client.Timeout);
        cancellationToken = timeout.Token;
        using (request)
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Metagraph Storage returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            if (response.Content.Headers.ContentLength > maxResponseBytes)
                throw new InvalidDataException("Metagraph Storage response exceeds the configured size limit.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (true)
            {
                var remaining = (long)maxResponseBytes - buffer.Length;
                var count = await input.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, remaining + 1)), cancellationToken);
                if (count == 0) break;
                if (count > remaining) throw new InvalidDataException("Metagraph Storage response exceeds the configured size limit.");
                buffer.Write(chunk, 0, count);
            }
            buffer.Position = 0;
            return await JsonSerializer.DeserializeAsync<T>(buffer, JsonOptions, cancellationToken)
                ?? throw new JsonException("Metagraph Storage returned a null response.");
        }
    }
}
