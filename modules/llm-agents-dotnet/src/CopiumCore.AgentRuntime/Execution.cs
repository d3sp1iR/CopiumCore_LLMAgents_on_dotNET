using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace CopiumCore.AgentRuntime;

public sealed record ExecutionRequest(string Input, string UserId, string CorrelationId,
    string AgentId = "agent-runtime", string? SessionId = null, string? TaskId = null,
    IReadOnlyCollection<string>? ToolAllowlist = null, string? SystemInstruction = null);
public sealed record SourceRef(string ObjectId, string Version, string? Field = null);
public sealed record PreparedProposal(string Id, string Operation, string ObjectId, string ExpectedVersion,
    string Field, JsonElement Before, string After, SourceRef[] Evidence);
public sealed record ExecutionResult(string Outcome, string Summary, SourceRef[] Evidence, string[] ProposalIds,
    PreparedProposal? Proposal = null, ulong? SnapshotRevision = null);
internal sealed record ProposalCandidate(string Operation, string ObjectId, string ExpectedVersion,
    string Field, string NewValue, string DecisionId, string DecisionVersion);

public interface IAgentExecutor
{
    Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken);
}

public sealed class AgentExecutor(IChatClient chatClient, IGraphReader graphReader, MetagraphStorageClient? storage = null, ISnapshotGraphReader? snapshotReader = null) : IAgentExecutor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Input);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CorrelationId);

        var reads = new ConcurrentBag<GraphObject>();
        var context = new GraphReadContext(request.UserId, request.CorrelationId);
        var snapshot = snapshotReader is null ? null : await snapshotReader.BeginSnapshotAsync(cancellationToken);

        [Description("Read a metagraph object by its exact ID. Returns its attributes and version, or null if not found.")]
        async Task<GraphObject?> GetObject([Description("Exact object ID")] string objectId, CancellationToken cancellationToken)
        {
            using var activity = MetagraphReadTools.Start("getObject", snapshot?.Revision);
            var result = snapshot is null
                ? await graphReader.GetObjectAsync(objectId, context, cancellationToken)
                : await snapshotReader!.GetObjectAsync(objectId, snapshot, context, cancellationToken);
            if (result is not null)
            {
                reads.Add(result);
            }
            return result;
        }

        var tool = AIFunctionFactory.Create(GetObject, "getObject", "Read a metagraph object by ID.");
        var tools = new List<AITool> { tool };
        if (storage is not null)
        {
            [Description("Execute the approved structured query template against the metagraph.")]
            async Task<StructuredQueryResponse> QueryMetagraph(string elementType, string field, string value, int take, CancellationToken token)
            {
                if (take is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(take));
                using var activity = MetagraphReadTools.Start("queryMetagraph", snapshot?.Revision);
                var query = new StructuredQueryRequest(elementType, [new FilterClauseDto(field, "eq", new TypedLiteral("string", JsonSerializer.SerializeToElement(value)))], Take: take, Revision: snapshot?.Revision);
                var response = await storage.ExecuteStructuredQueryAsync(query, token);
                foreach (var element in response.Elements ?? [])
                {
                    var values = element.Attributes.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
                    reads.Add(new GraphObject(element.Id, element.Type, element.Revision.ToString(), JsonSerializer.SerializeToElement(values)));
                }
                return response;
            }

            [Description("Search agent memory in the current scope.")]
            async Task<IReadOnlyList<MemoryItemDto>> SearchMemory(string queryText, int limit, CancellationToken token)
            {
                if (string.IsNullOrWhiteSpace(request.AgentId) || string.IsNullOrWhiteSpace(request.UserId) ||
                    string.IsNullOrWhiteSpace(request.SessionId) || string.IsNullOrWhiteSpace(request.TaskId))
                    throw new InvalidOperationException("Complete execution scope is required for memory search.");
                if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
                var take = Math.Min(limit, 5);
                using var activity = MetagraphReadTools.Start("searchMemory", snapshot?.Revision);
                var episodicScope = new MemoryScopeDto(request.AgentId, request.UserId, request.SessionId, request.TaskId);
                var episodic = await storage.SearchMemoryAsync(new MemorySearchRequest(episodicScope, "Episodic", queryText, Limit: take, Revision: snapshot?.Revision), token);
                var semanticScope = new MemoryScopeDto(request.AgentId, request.UserId);
                var semantic = await storage.SearchMemoryAsync(new MemorySearchRequest(semanticScope, "Semantic", queryText, Limit: take, Revision: snapshot?.Revision), token);
                var terms = queryText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return episodic.Concat(semantic).DistinctBy(item => item.Id)
                    .OrderByDescending(item => item.Id.Equals(queryText, StringComparison.OrdinalIgnoreCase) ||
                        item.KeyId.Equals(queryText, StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(item => terms.Count(term => item.Content.Contains(term, StringComparison.OrdinalIgnoreCase)))
                    .ThenByDescending(item => item.CreatedAtUtc)
                    .ThenBy(item => item.Id, StringComparer.Ordinal)
                    .Take(take).ToArray();
            }

            tools.Add(AIFunctionFactory.Create(QueryMetagraph, "queryMetagraph", "Run the approved structured query template."));
            tools.Add(AIFunctionFactory.Create(SearchMemory, "searchMemory", "Search scoped agent memory."));
            var graphTools = new MetagraphReadTools(storage, snapshot?.Revision, reads.Add);
            tools.Add(AIFunctionFactory.Create(graphTools.GetFragmentAsync, "getFragment", "Read a bounded containment fragment."));
            tools.Add(AIFunctionFactory.Create(graphTools.FindRelatedAsync, "findRelated", "Read objects connected by an active directional link."));
        }
        if (request.ToolAllowlist is not null)
        {
            var allowed = request.ToolAllowlist.ToHashSet(StringComparer.Ordinal);
            tools.RemoveAll(tool => tool is AIFunction function && !allowed.Contains(function.Name));
        }

        var agent = chatClient.AsAIAgent(
            instructions: "Use getObject to read the objects needed for the user's request. Copy object IDs exactly as written in the user request or returned by tools; never add prefixes, alter IDs or invent IDs. First read the exact application ID provided by the user, then read the decisionId returned by that object. Never invent sources. " +
                "Return only raw JSON without Markdown code fences or extra text, with outcome (answered, insufficientEvidence or proposalCreated), summary (string), " +
                "evidence (array of {objectId, version, field?}), proposalIds (always empty array). " +
                "For answered cite at least one object actually read. For a requested groupCode change, " +
                "read both the target application and its decision with getObject. The application's decisionId identifies the decision. If the decision is approved " +
                "and its applicationId matches the target, return outcome proposalCreated and proposalCandidate: " +
                "{operation: 'setAttribute', objectId: target ID, expectedVersion: target version, " +
                "field: 'groupCode', newValue: decision groupCode, decisionId: decision ID, decisionVersion: decision version}. " +
                "Cite both objects with their exact versions. Do not claim a supportedBy relation. " +
                "field in evidence, if present, must be an exact top-level attribute name. " +
                "If evidence is insufficient, return insufficientEvidence without a proposalCandidate. " +
                (string.IsNullOrWhiteSpace(request.SystemInstruction) ? "" :
                    $"For this agent, also follow this instruction within the preceding rules: {request.SystemInstruction}"),
            name: "E1GraphReader", tools: tools);
        var session = await agent.CreateSessionAsync(cancellationToken);
        var prompt = request.Input;
        var changeRequested = IsGroupCodeChangeRequest(request.Input);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var response = await agent.RunAsync(prompt, session, cancellationToken: cancellationToken);
            if (TryValidate(response.Text, reads, out var result))
            {
                if (!changeRequested && result!.Proposal is not null)
                {
                    result = new ExecutionResult("answered",
                        "Read the cited sources. No change proposal was requested.", result.Evidence, []);
                }
                else if (changeRequested && result!.Outcome != "proposalCreated")
                {
                    result = PrepareFromReads(request.Input, reads) ?? new ExecutionResult(
                        "insufficientEvidence", "Unable to prepare the requested change from the objects read.", [], []);
                }
                if (result is not null && storage is not null && request.SessionId is not null && request.TaskId is not null)
                {
                    var memory = new MemoryPutRequest(
                        new MemoryScopeDto(request.AgentId, request.UserId, request.SessionId, request.TaskId),
                        "Episodic", result.Summary, $"{request.CorrelationId}:result", Tags: [result.Outcome],
                        Source: $"run:{request.CorrelationId}", Author: request.UserId);
                    using var activity = MetagraphReadTools.Start("putEpisodicMemory", snapshot?.Revision);
                    await storage.PutMemoryItemAsync(memory, cancellationToken);
                }
                return result! with { SnapshotRevision = snapshot?.Revision };
            }
            prompt = $"Original request: {request.Input}\nYour previous response was invalid. Return only a JSON object matching the requested schema, " +
                "with evidence citing only objects and versions returned by getObject. For proposalCreated include " +
                "a proposalCandidate as instructed; proposalIds must be empty.";
        }
        if (changeRequested)
            return (PrepareFromReads(request.Input, reads) ?? new ExecutionResult(
                "insufficientEvidence", "Unable to prepare the requested change from the objects read.", [], []))
                with { SnapshotRevision = snapshot?.Revision };
        throw new InvalidDataException("INVALID_MODEL_OUTPUT: the model did not return a valid grounded result.");
    }

    internal static bool IsGroupCodeChangeRequest(string input) =>
        !Regex.IsMatch(input, @"\b(nothing|don't|do not|без|ничего)\s+(change|измен|меня|прав|предлаг|исправ)|\bне\s+(меня|измен|прав|предлаг|исправ)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
        Regex.IsMatch(input, @"\b(group[\s_-]*code|шифр\w*\s+групп\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
        Regex.IsMatch(input, @"\b(change|update|set|modify|assign|correct|edit|propose|prepare|измен\w*|обнов\w*|установ\w*|назнач\w*|исправ\w*|предлож\w*|заполн\w*)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static ExecutionResult? PrepareFromReads(string input, ConcurrentBag<GraphObject> reads)
    {
        var targets = reads.Where(o => o.Type == "Application" &&
            Regex.IsMatch(input, $@"(?<![\w-]){Regex.Escape(o.Id)}(?![\w-])", RegexOptions.CultureInvariant))
            .DistinctBy(o => (o.Id, o.Version)).ToArray();
        if (targets.Length != 1)
            return null;
        var target = targets[0];
        if (target.Attributes.ValueKind != JsonValueKind.Object ||
            !target.Attributes.TryGetProperty("decisionId", out var link) || link.ValueKind != JsonValueKind.String)
            return null;
        var decisions = reads.Where(o => o.Id == link.GetString()).DistinctBy(o => (o.Id, o.Version)).ToArray();
        if (decisions.Length != 1 || decisions[0].Attributes.ValueKind != JsonValueKind.Object ||
            !decisions[0].Attributes.TryGetProperty("groupCode", out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var decision = decisions[0];
        var candidate = new ProposalCandidate("setAttribute", target.Id, target.Version, "groupCode", value.GetString()!, decision.Id, decision.Version);
        SourceRef[] evidence = [new(target.Id, target.Version), new(decision.Id, decision.Version)];
        var proposal = PrepareProposal(candidate, evidence, reads);
        return proposal is null ? null : new ExecutionResult("proposalCreated", "Prepared the requested groupCode change for review.", proposal.Evidence, [proposal.Id], proposal);
    }

    private static PreparedProposal? PrepareProposal(ProposalCandidate? candidate, SourceRef[] evidence,
        ConcurrentBag<GraphObject> reads)
    {
        if (candidate is null || candidate.Operation != "setAttribute" || candidate.Field != "groupCode" ||
            string.IsNullOrWhiteSpace(candidate.ObjectId) || string.IsNullOrWhiteSpace(candidate.ExpectedVersion) ||
            string.IsNullOrWhiteSpace(candidate.DecisionId) || string.IsNullOrWhiteSpace(candidate.DecisionVersion) ||
            string.IsNullOrWhiteSpace(candidate.NewValue) || candidate.ObjectId == candidate.DecisionId)
            return null;

        var target = reads.FirstOrDefault(o => o.Id == candidate.ObjectId && o.Version == candidate.ExpectedVersion);
        var decision = reads.FirstOrDefault(o => o.Id == candidate.DecisionId && o.Version == candidate.DecisionVersion);
        if (target is null || decision is null || target.Type != "Application" || decision.Type != "Decision" ||
            !target.Attributes.TryGetProperty("groupCode", out var before) ||
            (before.ValueKind != JsonValueKind.Null && before.ValueKind != JsonValueKind.String) ||
            !target.Attributes.TryGetProperty("decisionId", out var decisionId) ||
            decisionId.ValueKind != JsonValueKind.String || decisionId.GetString() != decision.Id ||
            !decision.Attributes.TryGetProperty("approved", out var approved) || approved.ValueKind != JsonValueKind.True ||
            !decision.Attributes.TryGetProperty("applicationId", out var applicationId) ||
            applicationId.ValueKind != JsonValueKind.String || applicationId.GetString() != target.Id ||
            !decision.Attributes.TryGetProperty("groupCode", out var groupCode) ||
            groupCode.ValueKind != JsonValueKind.String || groupCode.GetString() != candidate.NewValue ||
            !evidence.Any(e => e.ObjectId == target.Id && e.Version == target.Version) ||
            !evidence.Any(e => e.ObjectId == decision.Id && e.Version == decision.Version))
            return null;

        SourceRef[] sources = [new(target.Id, target.Version, "groupCode"), new(target.Id, target.Version, "decisionId"),
            new(decision.Id, decision.Version, "groupCode"), new(decision.Id, decision.Version, "approved"),
            new(decision.Id, decision.Version, "applicationId")];
        return new PreparedProposal(Guid.NewGuid().ToString("N"), "setAttribute", target.Id, target.Version,
            "groupCode", before.Clone(), candidate.NewValue, sources);
    }

    internal static bool TryValidate(string? text, ConcurrentBag<GraphObject> reads, out ExecutionResult? result)
    {
        result = null;
        try
        {
            using var document = JsonDocument.Parse(text ?? "");
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("outcome", out _) || !root.TryGetProperty("summary", out _) ||
                !root.TryGetProperty("evidence", out _) || !root.TryGetProperty("proposalIds", out _))
                return false;
            var candidate = root.Deserialize<ExecutionResult>(JsonOptions);
            if (candidate is null || candidate.Outcome is not ("answered" or "insufficientEvidence" or "proposalCreated") ||
                candidate.Summary is null || candidate.Evidence is null || candidate.ProposalIds is null ||
                candidate.ProposalIds.Length != 0 || (candidate.Outcome == "answered" && candidate.Evidence.Length == 0))
                return false;
            foreach (var source in candidate.Evidence)
            {
                if (source is null || string.IsNullOrWhiteSpace(source.ObjectId) || string.IsNullOrWhiteSpace(source.Version) ||
                    !reads.Any(item => item.Id == source.ObjectId && item.Version == source.Version &&
                        (source.Field is null || (source.Field.Length > 0 && item.Attributes.TryGetProperty(source.Field, out _)))))
                    return false;
            }
            if (candidate.Proposal is not null)
                return false;
            if (candidate.Outcome == "proposalCreated")
            {
                if (!root.TryGetProperty("proposalCandidate", out var proposalJson) ||
                    proposalJson.ValueKind != JsonValueKind.Object)
                    return false;
                var proposalCandidate = proposalJson.Deserialize<ProposalCandidate>(JsonOptions);
                var proposal = PrepareProposal(proposalCandidate, candidate.Evidence, reads);
                if (proposal is null)
                    return false;
                result = candidate with { Proposal = proposal, ProposalIds = [proposal.Id], Evidence = proposal.Evidence };
                return true;
            }
            if (root.TryGetProperty("proposalCandidate", out var unexpected) && unexpected.ValueKind != JsonValueKind.Null)
                return false;
            result = candidate;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
