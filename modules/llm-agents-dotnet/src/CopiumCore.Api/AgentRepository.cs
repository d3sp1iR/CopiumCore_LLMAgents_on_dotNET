using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

public sealed record StoredAgent(AgentDefinition Definition, bool Archived, string OwnerId = "demo-user");

public interface IAgentRepository
{
    IReadOnlyList<StoredAgent> Load();
    void Save(AgentDefinition agent, bool archived, string ownerId = "demo-user");
}

public sealed class SqliteAgentRepository(IConfiguration configuration) : IAgentRepository
{
    static SqliteAgentRepository() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());

    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = configuration["CopiumCore:SqlitePath"] ?? "copiumcore-e2.db",
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public IReadOnlyList<StoredAgent> Load()
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Initialize(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT definition_json, archived, owner_id FROM agents ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var result = new List<StoredAgent>();
        while (reader.Read())
        {
            var agent = JsonSerializer.Deserialize<AgentDefinition>(reader.GetString(0));
            if (agent is not null) result.Add(new StoredAgent(agent, reader.GetBoolean(1), reader.GetString(2)));
        }
        return result;
    }

    public void Save(AgentDefinition agent, bool archived, string ownerId = "demo-user")
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Initialize(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO agents(id,definition_json,archived,owner_id) VALUES($id,$definition,$archived,$owner) ON CONFLICT(id) DO UPDATE SET definition_json=$definition,archived=$archived";
        command.Parameters.AddWithValue("$owner", ownerId);
        command.Parameters.AddWithValue("$id", agent.Id);
        command.Parameters.AddWithValue("$definition", JsonSerializer.Serialize(agent));
        command.Parameters.AddWithValue("$archived", archived ? 1 : 0);
        command.ExecuteNonQuery();
    }

    private static void Initialize(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE IF NOT EXISTS agents (id TEXT PRIMARY KEY, definition_json TEXT NOT NULL, archived INTEGER NOT NULL DEFAULT 0)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT 1 FROM pragma_table_info('agents') WHERE name='owner_id'";
        if (command.ExecuteScalar() is null)
        {
            command.CommandText = "ALTER TABLE agents ADD COLUMN owner_id TEXT NOT NULL DEFAULT 'demo-user'";
            command.ExecuteNonQuery();
        }
    }
}
