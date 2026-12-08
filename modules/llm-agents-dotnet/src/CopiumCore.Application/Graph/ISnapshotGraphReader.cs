namespace CopiumCore.Application.Graph;

public sealed record GraphSnapshot(ulong Revision);

public interface ISnapshotGraphReader
{
    Task<GraphSnapshot> BeginSnapshotAsync(CancellationToken cancellationToken = default);
    Task<GraphObject?> GetObjectAsync(string objectId, GraphSnapshot snapshot, GraphReadContext context,
        CancellationToken cancellationToken);
}
