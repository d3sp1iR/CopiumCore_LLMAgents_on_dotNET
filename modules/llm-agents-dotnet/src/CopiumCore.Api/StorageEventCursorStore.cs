using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

public sealed class StorageEventCursorStore(IConfiguration configuration)
{
    static StorageEventCursorStore() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());

    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = configuration["CopiumCore:SqlitePath"] ?? "copiumcore-e2.db",
        Mode = SqliteOpenMode.ReadWriteCreate
    }.ToString();

    public ulong Load(string source = "metagraph")
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT next_revision FROM storage_event_cursors WHERE source=$source";
        command.Parameters.AddWithValue("$source", source);
        return command.ExecuteScalar() is long value ? (ulong)value : 0;
    }

    public void Save(ulong nextRevision, string source = "metagraph")
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO storage_event_cursors(source,next_revision) VALUES($source,$revision) ON CONFLICT(source) DO UPDATE SET next_revision=$revision";
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$revision", (long)nextRevision);
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS storage_event_cursors(source TEXT PRIMARY KEY,next_revision INTEGER NOT NULL)";
        command.ExecuteNonQuery();
        return connection;
    }
}
