using System.Text.Json;
using CopiumCore.Application.Graph;

namespace CopiumCore.Api;

internal sealed record FreshnessCheck(IReadOnlyList<StalenessReason> Reasons, IReadOnlyList<GraphVersionCondition> Versions)
{
    public string State => Reasons.Any(reason => reason.Code is "SOURCE_UNAVAILABLE" or "SOURCE_NOT_FOUND")
        ? "unknown"
        : Reasons.Count == 0 ? "current" : "stale";
}

internal static class ProposalFreshness
{
    public static async Task<FreshnessCheck> CheckAsync(ProposalView proposal, GraphReadContext context,
        Func<string, GraphReadContext, CancellationToken, Task<GraphObject?>> read, CancellationToken cancellationToken)
    {
        var reasons = new List<StalenessReason>();
        var versions = new List<GraphVersionCondition>();
        var dependencies = proposal.Evidence.GroupBy(source => source.ObjectId, StringComparer.Ordinal).ToArray();
        var decisionIds = dependencies.Where(group => group.Key != proposal.TargetObjectId &&
            group.Any(source => source.Field == "applicationId")).Select(group => group.Key).Take(2).ToArray();
        var decisionId = decisionIds.Length == 1 ? decisionIds[0] : null;

        foreach (var group in dependencies)
        {
            var expected = group.First().Version;
            try
            {
                var current = await read(group.Key, context, cancellationToken);
                if (current is null)
                {
                    reasons.Add(new(group.Key, expected, null, "SOURCE_NOT_FOUND"));
                    continue;
                }

                if (group.Any(source => source.Version != expected))
                {
                    reasons.Add(new(group.Key, expected, current.Version, "SOURCE_VERSION_CHANGED"));
                    continue;
                }

                if (current.Version != expected)
                {
                    foreach (var field in group.Select(source => source.Field).Distinct(StringComparer.Ordinal))
                    {
                        if (!Matches(proposal, current, field, decisionId))
                            reasons.Add(new(group.Key, expected, current.Version, "SOURCE_VERSION_CHANGED", field));
                    }
                }
                versions.Add(new(group.Key, current.Version));
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                reasons.Add(new(group.Key, expected, null, "SOURCE_UNAVAILABLE"));
            }
        }

        if (dependencies.Length == 0)
            reasons.Add(new(proposal.TargetObjectId, "", null, "SOURCE_UNAVAILABLE"));
        return new(reasons, versions);
    }

    private static bool Matches(ProposalView proposal, GraphObject current, string? field, string? decisionId)
    {
        if (proposal.Field != "groupCode" || field is null || current.Attributes.ValueKind != JsonValueKind.Object ||
            !current.Attributes.TryGetProperty(field, out var actual))
            return false;

        if (current.Id == proposal.TargetObjectId && current.Type == "Application")
        {
            if (field == "groupCode") return JsonElement.DeepEquals(actual, proposal.Before);
            return field == "decisionId" && decisionId is not null &&
                actual.ValueKind == JsonValueKind.String && actual.GetString() == decisionId;
        }

        if (current.Id != decisionId || current.Type != "Decision")
            return false;

        return field switch
        {
            "groupCode" => JsonElement.DeepEquals(actual, proposal.After),
            "approved" => actual.ValueKind == JsonValueKind.True,
            "applicationId" => actual.ValueKind == JsonValueKind.String && actual.GetString() == proposal.TargetObjectId,
            _ => false
        };
    }
}
