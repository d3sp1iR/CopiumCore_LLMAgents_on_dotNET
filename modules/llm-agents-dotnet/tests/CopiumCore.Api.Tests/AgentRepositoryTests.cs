using System.Text.Json;
using CopiumCore.Api;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class AgentRepositoryTests
{
    [Fact]
    public void AgentDefinitionSurvivesRepositoryReloadAndArchive()
    {
        var database = Path.Combine(Path.GetTempPath(), $"copiumcore-agent-{Guid.NewGuid():N}.db");
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["CopiumCore:SqlitePath"] = database }).Build();
            var first = new SqliteAgentRepository(config);
            var agent = new AgentDefinition("agent-1", "2", "name", "purpose", "local", "instruction", [],
                JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), true);
            first.Save(agent, false);
            first.Save(agent with { Enabled = false }, true);
            var stored = new SqliteAgentRepository(config).Load();
            var item = Assert.Single(stored);
            Assert.Equal("agent-1", item.Definition.Id);
            Assert.Equal("2", item.Definition.Version);
            Assert.True(item.Archived);
            Assert.False(item.Definition.Enabled);
        }
        finally { if (File.Exists(database)) File.Delete(database); }
    }
}
