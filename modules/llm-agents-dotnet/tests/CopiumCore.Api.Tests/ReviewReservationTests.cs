using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class ReviewReservationTests
{
    [Fact]
    public async Task ReservedDecisionKeyCannotBeReusedAcrossProposalsOrActions()
    {
        var directory = Directory.CreateTempSubdirectory("copiumcore-review-key-");
        try
        {
            await using var store = Open(directory);
            await store.SaveAsync(Proposal("first"));
            await store.SaveAsync(Proposal("second"));

            var applying = await store.BeginApplyAsync("first", 1, "shared", "operation-1");
            Assert.Equal("applying", applying?.Status);
            Assert.Null(await store.BeginApplyAsync("second", 1, "shared", "operation-2"));
            Assert.Null(await store.DecideAsync("second", "reject", "test", 1, "shared"));
            Assert.Equal("pendingReview", (await store.GetAsync("second"))?.Status);

            var receipt = await store.CompleteApplyAsync("first", 2, "shared", "operation-1");
            Assert.Equal("approved", receipt?.Status);
            Assert.Equal(receipt, await store.GetReplayAsync("first", "approve", "shared", 1));
            Assert.Null(await store.GetReplayAsync("second", "approve", "shared", 1));
            Assert.Null(await store.GetReplayAsync("first", "reject", "shared", 1));
            Assert.Null(await store.BeginApplyAsync("second", 1, "shared", "operation-2"));
            Assert.Single(await store.AuditAsync("first"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReconciledRemoteDecisionKeepsItsReceiptAndRecordsOneAuditEntry()
    {
        var directory = Directory.CreateTempSubdirectory("copiumcore-remote-key-");
        try
        {
            await using var store = Open(directory);
            await store.SaveAsync(Proposal("remote"));
            Assert.True(await store.AttachRemoteAsync("remote", "remote-42", 42, "Pending"));
            Assert.NotNull(await store.BeginApplyAsync("remote", 1, "decision-key", "remote-decision-remote-42"));
            Assert.True(await store.MarkReconcilingAsync("remote", "remote-decision-remote-42", "response lost"));
            Assert.True(await store.ReconcileRemoteAsync("remote-42", "Approved", 43));
            Assert.False(await store.ReconcileRemoteAsync("remote-42", "Approved", 43));

            var receipt = await store.GetReplayAsync("remote", "approve", "decision-key", 1);
            Assert.Equal("approved", receipt?.Status);
            Assert.Equal(43UL, (await store.GetAsync("remote"))?.CommittedRevision);
            var audit = Assert.Single(await store.AuditAsync("remote"));
            Assert.Equal("remote-decision-remote-42", audit.OperationId);
            Assert.Equal("approve", audit.Action);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static SqliteReviewStore Open(DirectoryInfo directory)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["CopiumCore:SqlitePath"] = Path.Combine(directory.FullName, "review.db") }).Build();
        return new(config, NullLogger<SqliteReviewStore>.Instance);
    }

    private static ProposalView Proposal(string id) =>
        new(id, "run-1", "pendingReview", "req-17", "groupCode",
            JsonSerializer.SerializeToElement<string?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"),
            "approved decision", [new SourceRef("doc-9", "3", "groupCode")]);
}
