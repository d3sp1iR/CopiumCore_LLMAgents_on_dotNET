using System.Text.Json;

namespace CopiumCore.Infrastructure.Metagraph;

public sealed record StorageEvent(string EventId, ulong Revision, string EventType, string? SubjectId,
    DateTimeOffset TimestampUtc, JsonElement? Payload = null);

public sealed record StorageEventBatch(IReadOnlyList<StorageEvent> Events, ulong NextRevision, bool HasGap);

public sealed class StorageEventCursor(ulong nextRevision = 0)
{
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    public ulong NextRevision { get; private set; } = nextRevision;
    public bool GapDetected { get; private set; }

    public IReadOnlyList<StorageEvent> Accept(IEnumerable<StorageEvent> events)
    {
        var ordered = events.OrderBy(item => item.Revision).ToArray();
        var accepted = new List<StorageEvent>();
        foreach (var item in ordered)
        {
            if (item.Revision > NextRevision && NextRevision != 0) GapDetected = true;
            if (seen.Add(item.EventId)) accepted.Add(item);
            if (item.Revision >= NextRevision) NextRevision = item.Revision + 1;
        }
        return accepted;
    }
}
