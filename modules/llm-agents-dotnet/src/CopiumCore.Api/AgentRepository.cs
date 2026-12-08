using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CopiumCore.Api;

public sealed record StoredAgent(AgentDefinition Definition, bool Archived);

public interface IAgentRepository
{
    IReadOnlyList<StoredAgent> Load();
    void Save(AgentDefinition agent, bool archived);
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
        command.CommandText = "SELECT definition_json, archived FROM agents ORDER BY rowid";
        using var reader = command.ExecuteReader();
        var result = new List<StoredAgent>();
        while (reader.Read())
        {
            var agent = JsonSerializer.Deserialize<AgentDefinition>(reader.GetString(0));
            if (agent is not null) result.Add(new StoredAgent(agent, reader.GetBoolean(1)));
        }
        return result;
    }

    public void Save(AgentDefinition agent, bool archived)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Initialize(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO agents(id,definition_json,archived) VALUES($id,$definition,$archived) ON CONFLICT(id) DO UPDATE SET definition_json=$definition,archived=$archived";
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
    }
}
