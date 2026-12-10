using System.Text.Json;
using CopiumCore.Application.Graph;
using CopiumCore.Infrastructure.Metagraph;

namespace CopiumCore.Api;

public sealed class LocalFixtureAgentExecutor(ISnapshotGraphReader reader) : IAgentExecutor
{
    public async Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken cancellationToken)
    {
        var snapshot = await reader.BeginSnapshotAsync(cancellationToken);
        var context = new GraphReadContext(request.UserId, request.RunId);
        var target = await reader.GetObjectAsync("Atom#101", snapshot, context, cancellationToken);
        var decision = await reader.GetObjectAsync("Atom#202", snapshot, context, cancellationToken);
        if (target is null || decision is null ||
            !decision.Attributes.TryGetProperty("approved", out var approved) || approved.ValueKind != JsonValueKind.True ||
            !decision.Attributes.TryGetProperty("applicationId", out var applicationId) || applicationId.GetString() != target.Id ||
            !decision.Attributes.TryGetProperty("groupCode", out var groupCode) || groupCode.ValueKind != JsonValueKind.String)
            return new ExecutionResult("insufficientEvidence", "Local fixture did not contain a matching approved decision.", [], []);

        var sources = new[]
        {
            new SourceRef(target.Id, target.Version, "groupCode"),
            new SourceRef(decision.Id, decision.Version, "groupCode"),
            new SourceRef(decision.Id, decision.Version, "approved"),
            new SourceRef(decision.Id, decision.Version, "applicationId")
        };
        var before = target.Attributes.TryGetProperty("groupCode", out var existing) ? existing.Clone() : JsonSerializer.SerializeToElement<string?>(null);
        if (before.ValueKind == JsonValueKind.String && before.GetString() == groupCode.GetString())
            return new ExecutionResult("answered", $"Group code is already {groupCode.GetString()}.", sources, []);
        var proposal = new PreparedProposal(Guid.NewGuid().ToString("N"), target.Id, "groupCode", before,
            groupCode.Clone(), "Use the approved group code from the local decision fixture.", sources);
        return new ExecutionResult("proposalCreated", "Local fixture prepared a reviewer proposal from snapshot evidence.", sources, [proposal], snapshot.Revision);
    }
}
