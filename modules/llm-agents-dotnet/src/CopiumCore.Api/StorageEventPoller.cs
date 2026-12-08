using CopiumCore.Infrastructure.Metagraph;

namespace CopiumCore.Api;

public sealed class StorageEventPoller(
    MetagraphStorageClient storage,
    StorageEventCursorStore cursorStore,
    IReviewStore reviewStore,
    ILogger<StorageEventPoller> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cursor = new StorageEventCursor(cursorStore.Load());
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var events = await storage.GetEventsAsync(cursor.NextRevision, stoppingToken);
                var accepted = cursor.Accept(events);
                foreach (var group in accepted.Where(item => item.EventType == "ProposalCommitted").GroupBy(item => item.SubjectId).Where(group => group.Key is not null))
                {
                    var result = StorageReconciliation.FromEvents(group.Key!, group);
                    if (result.Confirmed)
                        await reviewStore.ReconcileRemoteAsync(result.RemoteProposalId, result.Status, result.CommittedRevision, stoppingToken);
                }
                cursorStore.Save(cursor.NextRevision);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Storage event polling failed; retaining cursor");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }
}
