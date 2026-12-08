using System.Text.Json;
using CopiumCore.Api;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class StorageEventCursorStoreTests
{
    [Fact]
    public void CursorSurvivesStoreRecreation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cursor-{Guid.NewGuid():N}.db");
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["CopiumCore:SqlitePath"] = path }).Build();
            new StorageEventCursorStore(config).Save(44);
            Assert.Equal(44UL, new StorageEventCursorStore(config).Load());
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
