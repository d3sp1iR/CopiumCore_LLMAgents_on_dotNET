using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

internal static class SqliteRunOutbox
{
    public static async Task InitializeAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = configuration["CopiumCore:SqlitePath"] ?? "copiumcore-e2.db",
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        // SQLite applies each trigger in the transaction that stores the run status.
        command.CommandText = """
            CREATE TRIGGER IF NOT EXISTS copium_run_accepted AFTER INSERT ON runs
            WHEN NEW.status = 'queued' BEGIN
              INSERT OR IGNORE INTO outbox(event_id, type, aggregate_id, payload)
              VALUES('evt-run-' || NEW.id || '-accepted', 'llm.run.accepted', NEW.id,
                     json_object('runId', NEW.id, 'agentId', NEW.agent_id, 'sessionId', NEW.session_id,
                                 'taskId', NEW.task_id, 'status', NEW.status));
            END;
            CREATE TRIGGER IF NOT EXISTS copium_run_terminal AFTER UPDATE OF status ON runs
            WHEN OLD.status IN ('queued', 'running') AND NEW.status IN ('succeeded', 'failed', 'cancelled', 'timedOut')
            BEGIN
              INSERT OR IGNORE INTO outbox(event_id, type, aggregate_id, payload)
              VALUES('evt-run-' || NEW.id || '-terminal', 'llm.run.finished', NEW.id,
                     json_object('runId', NEW.id, 'agentId', NEW.agent_id, 'sessionId', NEW.session_id,
                                 'taskId', NEW.task_id, 'status', NEW.status, 'errorCode', NEW.error_code));
            END;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
