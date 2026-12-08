using System.Text.Json;
using CopiumCore.Infrastructure.Metagraph;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class StorageEventCursorTests
{
    [Fact]
    public void DeduplicatesEventsAdvancesCursorAndDetectsGaps()
    {
        var cursor = new StorageEventCursor(10);
        var events = new[]
        {
            Event("e-11", 11), Event("e-11", 11), Event("e-13", 13)
        };
        var accepted = cursor.Accept(events);
        Assert.Equal(new[] { "e-11", "e-13" }, accepted.Select(item => item.EventId));
        Assert.Equal(14UL, cursor.NextRevision);
        Assert.True(cursor.GapDetected);
        Assert.Empty(cursor.Accept([Event("e-11", 11)]));
    }

    [Fact]
    public void ReconciliationConfirmsProposalOnlyFromMatchingCommitEvent()
    {
        var unrelated = StorageReconciliation.FromEvents("remote-1", [Event("other", 43)]);
        Assert.False(unrelated.Confirmed);
        var committed = StorageReconciliation.FromEvents("remote-1", [new StorageEvent("e-44", 44, "ProposalCommitted", "remote-1", DateTimeOffset.UtcNow)]);
        Assert.True(committed.Confirmed);
        Assert.Equal(44UL, committed.CommittedRevision);
    }

    private static StorageEvent Event(string id, ulong revision) =>
        new(id, revision, "ElementUpdated", "Atom#1", DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(new { }));
}
