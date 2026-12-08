namespace CopiumCore.Infrastructure.Metagraph;

public sealed record ReconciliationResult(string RemoteProposalId, string Status, ulong? CommittedRevision, bool Confirmed);

public static class StorageReconciliation
{
    public static ReconciliationResult FromEvents(string remoteProposalId, IEnumerable<StorageEvent> events)
    {
        var match = events
            .Where(item => item.EventType == "ProposalCommitted" &&
                (item.SubjectId == remoteProposalId || item.Payload is { } payload &&
                    payload.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    payload.TryGetProperty("proposalId", out var id) && id.GetString() == remoteProposalId))
            .OrderByDescending(item => item.Revision)
            .FirstOrDefault();
        return match is null
            ? new(remoteProposalId, "reconciling", null, false)
            : new(remoteProposalId, "Approved", match.Revision, true);
    }
}
