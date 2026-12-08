using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

public sealed record ReviewDecision(string ProposalId, string Status, string? OperationId, string? Reason, int Version);
public sealed record OutboxEvent(string EventId, string Type, string AggregateId, string Payload, int Attempts, bool Published);
public sealed record AuditEvent(string EventId, string ProposalId, string Action, string Status, string? OperationId, string CreatedAt);

public interface IReviewStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ProposalView proposal, CancellationToken cancellationToken = default);
    Task<ProposalView?> GetAsync(string id, CancellationToken cancellationToken = default);
    Task<bool> AttachRemoteAsync(string id, string remoteProposalId, ulong snapshotRevision, string remoteStatus, CancellationToken cancellationToken = default);
    Task<bool> MarkReconcilingAsync(string id, string operation, string reason, CancellationToken cancellationToken = default);
    Task<bool> SaveRemoteDecisionAsync(string id, int expectedVersion, string remoteStatus, ulong? committedRevision, CancellationToken cancellationToken = default);
    Task<bool> ReconcileRemoteAsync(string remoteProposalId, string remoteStatus, ulong? committedRevision, CancellationToken cancellationToken = default);
    Task<ReviewDecision?> DecideAsync(string id, string decision, string? reason, int expectedVersion, string idempotencyKey, string? operationIdOverride = null, CancellationToken cancellationToken = default);
    Task<ReviewDecision?> BeginApplyAsync(string id, int expectedVersion, string idempotencyKey, string operationId, CancellationToken cancellationToken = default);
    Task<ReviewDecision?> CompleteApplyAsync(string id, int applyingVersion, string idempotencyKey, string operationId, CancellationToken cancellationToken = default);
    Task ReleaseApplyAsync(string id, int applyingVersion, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutboxEvent>> PendingEventsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditEvent>> AuditAsync(string proposalId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ProposalsBySourceAsync(string sourceId, CancellationToken cancellationToken = default);
    Task MarkPublishedAsync(string eventId, CancellationToken cancellationToken = default);
}

public sealed class SqliteReviewStore(IConfiguration configuration, ILogger<SqliteReviewStore> logger) : IReviewStore, IAsyncDisposable
{
    static SqliteReviewStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());

    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = configuration["CopiumCore:SqlitePath"] ?? "copiumcore-e2.db",
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        logger.LogDebug("SQLite review store initialized at {DataSource}", connection.DataSource);
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS proposals (
              id TEXT PRIMARY KEY, run_id TEXT NOT NULL, status TEXT NOT NULL,
              target_object_id TEXT NOT NULL, field TEXT NOT NULL, before_json TEXT NOT NULL,
              after_json TEXT NOT NULL, reason TEXT NOT NULL, evidence_json TEXT NOT NULL,
              version INTEGER NOT NULL DEFAULT 1, decision_reason TEXT, operation_id TEXT,
              remote_proposal_id TEXT, snapshot_revision INTEGER, committed_revision INTEGER,
              remote_status TEXT, reconciling_reason TEXT);
            CREATE TABLE IF NOT EXISTS outbox (
              event_id TEXT PRIMARY KEY, type TEXT NOT NULL, aggregate_id TEXT NOT NULL,
              payload TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0,
              published INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS idempotency (
              key TEXT PRIMARY KEY, proposal_id TEXT NOT NULL, decision TEXT NOT NULL,
              response_json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit (
              event_id TEXT PRIMARY KEY, proposal_id TEXT NOT NULL, action TEXT NOT NULL,
              status TEXT NOT NULL, operation_id TEXT, created_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS provenance_index (
              source_id TEXT NOT NULL, source_version TEXT NOT NULL,
              proposal_id TEXT NOT NULL, field TEXT, PRIMARY KEY(source_id, source_version, proposal_id, field));
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        foreach (var column in new[] { ("remote_proposal_id", "TEXT"), ("snapshot_revision", "INTEGER"), ("committed_revision", "INTEGER"), ("remote_status", "TEXT"), ("reconciling_reason", "TEXT") })
        {
            var check = connection.CreateCommand(); check.CommandText = "SELECT 1 FROM pragma_table_info('proposals') WHERE name=$name"; check.Parameters.AddWithValue("$name", column.Item1);
            if (await check.ExecuteScalarAsync(cancellationToken) is null)
            {
                var alter = connection.CreateCommand(); alter.CommandText = $"ALTER TABLE proposals ADD COLUMN {column.Item1} {column.Item2}"; await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    public async Task SaveAsync(ProposalView proposal, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO proposals
            (id,run_id,status,target_object_id,field,before_json,after_json,reason,evidence_json)
            VALUES ($id,$run,$status,$target,$field,$before,$after,$reason,$evidence);
            INSERT OR IGNORE INTO outbox(event_id,type,aggregate_id,payload)
            VALUES ($event,$type,$id,$payload);
            """;
        command.Parameters.AddWithValue("$id", proposal.Id);
        command.Parameters.AddWithValue("$run", proposal.RunId);
        command.Parameters.AddWithValue("$status", proposal.Status);
        command.Parameters.AddWithValue("$target", proposal.TargetObjectId);
        command.Parameters.AddWithValue("$field", proposal.Field);
        command.Parameters.AddWithValue("$before", proposal.Before.GetRawText());
        command.Parameters.AddWithValue("$after", proposal.After.GetRawText());
        command.Parameters.AddWithValue("$reason", proposal.Reason);
        command.Parameters.AddWithValue("$evidence", JsonSerializer.Serialize(proposal.Evidence));
        command.Parameters.AddWithValue("$event", $"evt-{proposal.Id}");
        command.Parameters.AddWithValue("$type", "llm.proposal.created");
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(new { proposalId = proposal.Id, runId = proposal.RunId }));
        await command.ExecuteNonQueryAsync(cancellationToken);

        foreach (var (source, index) in proposal.Evidence.Select((source, index) => (source, index)))
        {
            var indexCommand = connection.CreateCommand();
            indexCommand.Transaction = transaction;
            indexCommand.CommandText = "INSERT OR IGNORE INTO provenance_index(source_id,source_version,proposal_id,field) VALUES($source,$version,$proposal,$field)";
            indexCommand.Parameters.AddWithValue("$source", source.ObjectId);
            indexCommand.Parameters.AddWithValue("$version", source.Version);
            indexCommand.Parameters.AddWithValue("$proposal", proposal.Id);
            indexCommand.Parameters.AddWithValue("$field", (object?)source.Field ?? DBNull.Value);
            await indexCommand.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<ProposalView?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT id,run_id,status,target_object_id,field,before_json,after_json,reason,evidence_json,version,remote_proposal_id,snapshot_revision,committed_revision,remote_status FROM proposals WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return ReadProposal(reader);
    }

    public async Task<bool> AttachRemoteAsync(string id, string remoteProposalId, ulong snapshotRevision, string remoteStatus, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "UPDATE proposals SET remote_proposal_id=$remote,snapshot_revision=$snapshot,remote_status=$status WHERE id=$id AND status='pendingReview'";
        command.Parameters.AddWithValue("$remote", remoteProposalId); command.Parameters.AddWithValue("$snapshot", (long)snapshotRevision); command.Parameters.AddWithValue("$status", remoteStatus); command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> MarkReconcilingAsync(string id, string operation, string reason, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "UPDATE proposals SET status='reconciling',operation_id=$operation,reconciling_reason=$reason WHERE id=$id AND status IN ('pendingReview','applying')";
        command.Parameters.AddWithValue("$operation", operation); command.Parameters.AddWithValue("$reason", reason); command.Parameters.AddWithValue("$id", id);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> SaveRemoteDecisionAsync(string id, int expectedVersion, string remoteStatus, ulong? committedRevision, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "UPDATE proposals SET status=$status,version=version+1,remote_status=$remote,committed_revision=$committed WHERE id=$id AND version=$version AND status='pendingReview'";
        command.Parameters.AddWithValue("$status", remoteStatus.Equals("Approved", StringComparison.OrdinalIgnoreCase) ? "approved" : remoteStatus.Equals("Rejected", StringComparison.OrdinalIgnoreCase) ? "rejected" : "reconciling");
        command.Parameters.AddWithValue("$remote", remoteStatus); command.Parameters.AddWithValue("$committed", (object?)committedRevision ?? DBNull.Value); command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$version", expectedVersion);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> ReconcileRemoteAsync(string remoteProposalId, string remoteStatus, ulong? committedRevision, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE proposals SET status='approved',version=version+1,remote_status=$remote,committed_revision=$committed,reconciling_reason=NULL WHERE remote_proposal_id=$remoteId AND status='reconciling'";
        command.Parameters.AddWithValue("$remote", remoteStatus); command.Parameters.AddWithValue("$committed", (object?)committedRevision ?? DBNull.Value); command.Parameters.AddWithValue("$remoteId", remoteProposalId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ReviewDecision?> BeginApplyAsync(string id, int expectedVersion, string idempotencyKey, string operationId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var replay = connection.CreateCommand();
        replay.CommandText = "SELECT response_json FROM idempotency WHERE key=$key";
        replay.Parameters.AddWithValue("$key", idempotencyKey);
        var replayJson = await replay.ExecuteScalarAsync(cancellationToken);
        if (replayJson is string response) return JsonSerializer.Deserialize<ReviewDecision>(response);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE proposals SET status='applying',version=version+1,operation_id=$operation WHERE id=$id AND status='pendingReview' AND version=$version";
        command.Parameters.AddWithValue("$operation", operationId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$version", expectedVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        return new ReviewDecision(id, "applying", operationId, null, expectedVersion + 1);
    }

    public async Task<ReviewDecision?> CompleteApplyAsync(string id, int applyingVersion, string idempotencyKey, string operationId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE proposals SET status='approved' WHERE id=$id AND status='applying' AND version=$version AND operation_id=$operation";
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$version", applyingVersion);
        update.Parameters.AddWithValue("$operation", operationId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        var result = new ReviewDecision(id, "approved", operationId, null, applyingVersion);
        var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO idempotency(key,proposal_id,decision,response_json) VALUES($key,$id,'approve',$response); INSERT INTO outbox(event_id,type,aggregate_id,payload) VALUES($event,'llm.proposal.approved',$id,$payload); INSERT INTO audit(event_id,proposal_id,action,status,operation_id,created_at) VALUES($audit,$id,'approve','approved',$operation,$created);";
        insert.Parameters.AddWithValue("$key", idempotencyKey);
        insert.Parameters.AddWithValue("$id", id);
        insert.Parameters.AddWithValue("$response", JsonSerializer.Serialize(result));
        insert.Parameters.AddWithValue("$event", $"evt-{id}-{applyingVersion}");
        insert.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(result));
        insert.Parameters.AddWithValue("$audit", $"audit-{id}-{applyingVersion}");
        insert.Parameters.AddWithValue("$operation", operationId);
        insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task ReleaseApplyAsync(string id, int applyingVersion, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE proposals SET status='pendingReview',version=version-1,operation_id=NULL WHERE id=$id AND status='applying' AND version=$version";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$version", applyingVersion);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ReviewDecision?> DecideAsync(string id, string decision, string? reason, int expectedVersion, string idempotencyKey, string? operationIdOverride = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = connection.CreateCommand();
        existing.Transaction = transaction;
        existing.CommandText = "SELECT proposal_id,response_json FROM idempotency WHERE key=$key";
        existing.Parameters.AddWithValue("$key", idempotencyKey);
        await using (var replay = await existing.ExecuteReaderAsync(cancellationToken))
            if (await replay.ReadAsync(cancellationToken)) return JsonSerializer.Deserialize<ReviewDecision>(replay.GetString(1));

        var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE proposals SET status=$status,version=version+1,decision_reason=$reason,operation_id=$operation WHERE id=$id AND status='pendingReview' AND version=$version";
        update.Parameters.AddWithValue("$status", decision == "approve" ? "approved" : "rejected");
        update.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
        var operationId = decision == "approve" ? operationIdOverride ?? $"op-{Guid.NewGuid():N}" : null;
        update.Parameters.AddWithValue("$operation", (object?)operationId ?? DBNull.Value);
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$version", expectedVersion);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        var result = new ReviewDecision(id, decision == "approve" ? "approved" : "rejected", operationId, reason, expectedVersion + 1);
        var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        var eventId = $"evt-{id}-{result.Version}";
        var auditId = $"audit-{id}-{result.Version}";
        insert.CommandText = "INSERT INTO idempotency(key,proposal_id,decision,response_json) VALUES($key,$id,$decision,$response); INSERT INTO outbox(event_id,type,aggregate_id,payload) VALUES($event,$type,$id,$payload); INSERT INTO audit(event_id,proposal_id,action,status,operation_id,created_at) VALUES($audit,$id,$decision,$status,$operation,$created);";
        insert.Parameters.AddWithValue("$key", idempotencyKey); insert.Parameters.AddWithValue("$id", id); insert.Parameters.AddWithValue("$decision", decision);
        insert.Parameters.AddWithValue("$response", JsonSerializer.Serialize(result)); insert.Parameters.AddWithValue("$event", eventId);
        insert.Parameters.AddWithValue("$type", decision == "approve" ? "llm.proposal.approved" : "llm.proposal.rejected"); insert.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(result));
        insert.Parameters.AddWithValue("$audit", auditId); insert.Parameters.AddWithValue("$status", result.Status);
        insert.Parameters.AddWithValue("$operation", (object?)operationId ?? DBNull.Value); insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<OutboxEvent>> PendingEventsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken); await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand(); command.CommandText = "SELECT event_id,type,aggregate_id,payload,attempts,published FROM outbox WHERE published=0 ORDER BY rowid";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken); var result = new List<OutboxEvent>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetBoolean(5)));
        return result;
    }

    public async Task<IReadOnlyList<string>> ProposalsBySourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT proposal_id FROM provenance_index WHERE source_id=$source ORDER BY proposal_id";
        command.Parameters.AddWithValue("$source", sourceId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetString(0));
        return result;
    }

    public async Task<IReadOnlyList<AuditEvent>> AuditAsync(string proposalId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT event_id,proposal_id,action,status,operation_id,created_at FROM audit WHERE proposal_id=$id ORDER BY created_at";
        command.Parameters.AddWithValue("$id", proposalId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<AuditEvent>();
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new AuditEvent(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5)));
        return result;
    }

    public async Task MarkPublishedAsync(string eventId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken); var command = connection.CreateCommand(); command.CommandText = "UPDATE outbox SET published=1,attempts=attempts+1 WHERE event_id=$id"; command.Parameters.AddWithValue("$id", eventId); await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken token) { var connection = new SqliteConnection(connectionString); await connection.OpenAsync(token); return connection; }
    private static ProposalView ReadProposal(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), JsonDocument.Parse(reader.GetString(5)).RootElement.Clone(), JsonDocument.Parse(reader.GetString(6)).RootElement.Clone(), reader.GetString(7), JsonSerializer.Deserialize<SourceRef[]>(reader.GetString(8)) ?? [], reader.GetInt32(9), reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : (ulong)reader.GetInt64(11), reader.IsDBNull(12) ? null : (ulong)reader.GetInt64(12), reader.IsDBNull(13) ? null : reader.GetString(13));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
