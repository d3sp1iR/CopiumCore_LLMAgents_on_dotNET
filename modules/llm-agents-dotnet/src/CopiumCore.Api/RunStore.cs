using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

public interface IRunStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task SaveSessionAsync(DemoSession session, CancellationToken cancellationToken = default);
    Task SaveRunAsync(RunEntry run, CancellationToken cancellationToken = default);
    Task<RunView?> GetRunAsync(string id, string ownerId = "demo-user", CancellationToken cancellationToken = default);
    Task<DemoSession?> GetSessionAsync(string id, string ownerId, CancellationToken cancellationToken = default);
    Task RecoverInterruptedAsync(CancellationToken cancellationToken = default);
}

public sealed class SqliteRunStore(IConfiguration configuration) : IRunStore
{
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private volatile bool initialized;
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = configuration["CopiumCore:SqlitePath"] ?? "copiumcore-e2.db",
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized) return;
        await initializationGate.WaitAsync(cancellationToken);
        try
        {
            if (initialized) return;
            await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS sessions (
              id TEXT PRIMARY KEY, agent_id TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS runs (
              id TEXT PRIMARY KEY, agent_id TEXT NOT NULL, session_id TEXT NOT NULL,
              task_id TEXT NOT NULL, input TEXT NOT NULL, status TEXT NOT NULL,
              deadline TEXT, result_json TEXT, error_code TEXT);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        var columns = connection.CreateCommand();
        columns.CommandText = "PRAGMA table_info(runs)";
        var hasDeadline = false;
        await using (var reader = await columns.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                if (string.Equals(reader.GetString(1), "deadline", StringComparison.OrdinalIgnoreCase)) hasDeadline = true;
        }
        if (!hasDeadline)
        {
            var migrate = connection.CreateCommand();
            migrate.CommandText = "ALTER TABLE runs ADD COLUMN deadline TEXT";
            await migrate.ExecuteNonQueryAsync(cancellationToken);
        }
            foreach (var (table, column, definition) in new[]
            {
                ("sessions", "owner_id", "TEXT NOT NULL DEFAULT 'demo-user'"),
                ("runs", "owner_id", "TEXT NOT NULL DEFAULT 'demo-user'"),
                ("runs", "agent_version", "TEXT NOT NULL DEFAULT '1'")
            })
            {
                var check = connection.CreateCommand();
                check.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name=$column";
                check.Parameters.AddWithValue("$column", column);
                if (await check.ExecuteScalarAsync(cancellationToken) is null)
                {
                    var migrate = connection.CreateCommand();
                    migrate.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
                    await migrate.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            initialized = true;
        }
        finally { initializationGate.Release(); }
    }

    public async Task SaveSessionAsync(DemoSession session, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO sessions(id,agent_id,owner_id) VALUES($id,$agent,$owner)";
        command.Parameters.AddWithValue("$id", session.SessionId);
        command.Parameters.AddWithValue("$agent", session.AgentId);
        command.Parameters.AddWithValue("$owner", session.OwnerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SaveRunAsync(RunEntry run, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO runs(id,agent_id,session_id,task_id,input,status,deadline,result_json,error_code,owner_id,agent_version)
            VALUES($id,$agent,$session,$task,$input,$status,$deadline,$result,$error,$owner,$agentVersion)
            ON CONFLICT(id) DO UPDATE SET status=$status,deadline=$deadline,result_json=$result,error_code=$error;
            """;
        command.Parameters.AddWithValue("$id", run.Id);
        command.Parameters.AddWithValue("$agent", run.Request.AgentId);
        command.Parameters.AddWithValue("$owner", run.OwnerId);
        command.Parameters.AddWithValue("$agentVersion", run.Agent.Version);
        command.Parameters.AddWithValue("$session", run.Request.SessionId);
        command.Parameters.AddWithValue("$task", run.Request.TaskId);
        command.Parameters.AddWithValue("$input", run.Request.Input);
        command.Parameters.AddWithValue("$status", run.Status);
        command.Parameters.AddWithValue("$deadline", (object?)run.Deadline?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$result", (object?)JsonSerializer.Serialize(run.Result) ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)run.ErrorCode ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE runs SET status='failed',error_code='RUN_INTERRUPTED' WHERE status IN ('queued','running')";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<DemoSession?> GetSessionAsync(string id, string ownerId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "SELECT id,agent_id FROM sessions WHERE id=$id AND owner_id=$owner";
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$owner", ownerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new DemoSession(reader.GetString(0), reader.GetString(1), ownerId) : null;
    }

    public async Task<RunView?> GetRunAsync(string id, string ownerId = "demo-user", CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,status,result_json,error_code,agent_version FROM runs WHERE id=$id AND owner_id=$owner";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$owner", ownerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var result = reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<RunResult>(reader.GetString(2));
        return new RunView(reader.GetString(0), reader.GetString(1), result, reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
