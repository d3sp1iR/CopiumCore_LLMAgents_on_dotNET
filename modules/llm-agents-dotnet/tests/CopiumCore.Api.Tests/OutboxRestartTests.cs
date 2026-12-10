using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class OutboxRestartTests
{
    [Fact]
    public async Task UndeliveredEventKeepsItsIdAcrossRestartAndConsumerCanDeduplicate()
    {
        var directory = Directory.CreateTempSubdirectory("copiumcore-outbox-");
        var args = new[] { "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={Path.Combine(directory.FullName, "state.db")}" };
        var effects = new ConcurrentDictionary<string, OutboxEvent>(StringComparer.Ordinal);
        var failing = new TestSink(effects, loseResponse: true);
        var recovered = new TestSink(effects, loseResponse: false);
        try
        {
            var proposal = new ProposalView("proposal-restart", "run-restart", "pendingReview", "req-17",
                "groupCode", JsonSerializer.SerializeToElement<string?>(null), JsonSerializer.SerializeToElement("ИУ5-31Б"),
                "Approved decision", [new SourceRef("doc-9", "3", "groupCode")]);

            OutboxEvent attempted;
            await using (var first = ApiApp.Build(args, services => services.AddSingleton<IEventSink>(failing)))
            {
                first.Urls.Add("http://127.0.0.1:0");
                await first.StartAsync();
                var store = first.Services.GetRequiredService<IReviewStore>();
                await store.SaveAsync(proposal);
                attempted = await failing.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var unsent = Assert.Single(await store.PendingEventsAsync());
                Assert.Equal(attempted.EventId, unsent.EventId);
                using var payload = JsonDocument.Parse(unsent.Payload);
                Assert.Equal(proposal.RunId, payload.RootElement.GetProperty("runId").GetString());
                await first.StopAsync();
            }

            await using (var second = ApiApp.Build(args, services => services.AddSingleton<IEventSink>(recovered)))
            {
                second.Urls.Add("http://127.0.0.1:0");
                await second.StartAsync();
                var replayed = await recovered.Delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(attempted.EventId, replayed.EventId);
                Assert.Single(effects);

                var store = second.Services.GetRequiredService<IReviewStore>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while ((await store.PendingEventsAsync(deadline.Token)).Count > 0)
                    await Task.Delay(20, deadline.Token);
                await second.StopAsync();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedRunPersistsOneTerminalEventWithTheSameRunId()
    {
        var folder = Directory.CreateTempSubdirectory("copiumcore-run-events-");
        try
        {
            var args = new[] { "--CopiumCore:UseSqlite=true", $"--CopiumCore:SqlitePath={Path.Combine(folder.FullName, "runs.db")}" };
            await using var host = ApiApp.Build(args);
            var runStore = host.Services.GetRequiredService<IRunStore>();
            var outbox = host.Services.GetRequiredService<IReviewStore>();
            var agent = new AgentDefinition("agent-1", "1", "name", "purpose", "local", "instruction",
                [], JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), true);
            var run = new RunEntry("run-interrupted", new RunCreate(agent.Id, "session-1", "task-1", "private input"), agent);
            await runStore.SaveRunAsync(run);
            run.Status = "running";
            await runStore.SaveRunAsync(run);
            await runStore.RecoverInterruptedAsync();
            await runStore.RecoverInterruptedAsync();

            var events = (await outbox.PendingEventsAsync()).Where(item => item.AggregateId == run.Id).ToArray();
            Assert.Equal(new[] { "llm.run.accepted", "llm.run.finished" }, events.Select(item => item.Type).ToArray());
            using var terminal = JsonDocument.Parse(events[1].Payload);
            Assert.Equal(run.Id, terminal.RootElement.GetProperty("runId").GetString());
            Assert.Equal("failed", terminal.RootElement.GetProperty("status").GetString());
            Assert.Equal("RUN_INTERRUPTED", terminal.RootElement.GetProperty("errorCode").GetString());
            Assert.DoesNotContain("private input", events[1].Payload);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            folder.Delete(recursive: true);
        }
    }

    private sealed class TestSink(ConcurrentDictionary<string, OutboxEvent> effects, bool loseResponse) : IEventSink
    {
        public TaskCompletionSource<OutboxEvent> Delivered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PublishAsync(OutboxEvent eventItem, CancellationToken cancellationToken)
        {
            effects.TryAdd(eventItem.EventId, eventItem);
            Delivered.TrySetResult(eventItem);
            return loseResponse ? Task.FromException(new HttpRequestException("Synthetic acknowledgement loss")) : Task.CompletedTask;
        }
    }
}
