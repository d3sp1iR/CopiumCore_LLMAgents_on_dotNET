namespace CopiumCore.Infrastructure.Metagraph;

public sealed record ProposalDependency(string ObjectId, string Field, string ExpectedValueJson);

public static class ProposalImpact
{
    public static bool IsAffected(ProposalDependency dependency, string objectId, string field, string currentValueJson)
    {
        if (!string.Equals(dependency.ObjectId, objectId, StringComparison.Ordinal) ||
            !string.Equals(dependency.Field, field, StringComparison.Ordinal)) return false;
        return !string.Equals(dependency.ExpectedValueJson, currentValueJson, StringComparison.Ordinal);
    }
}
