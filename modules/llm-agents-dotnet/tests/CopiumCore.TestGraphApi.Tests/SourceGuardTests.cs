using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.TestGraphApi.Tests;

public sealed class SourceGuardTests
{
    [Fact]
    public async Task WriteChecksTargetAndReadSourcesTogether()
    {
        await using var app = TestGraphApp.Build([]);
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        using var client = new HttpClient { BaseAddress = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

        using var edit = await client.PutAsJsonAsync("/objects/doc-9/attributes/groupCode",
            new GraphWriteRequest(JsonSerializer.SerializeToElement("ИУ5-32Б"), "3", "edit-decision"));
        edit.EnsureSuccessStatusCode();

        var apply = new GraphWriteRequest(JsonSerializer.SerializeToElement("ИУ5-31Б"), "7",
            "stale-approval", [new GraphExpectedSource("doc-9", "3")]);
        using var denied = await client.PutAsJsonAsync("/objects/req-17/attributes/groupCode", apply);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var unchanged = await client.GetFromJsonAsync<JsonElement>("/objects/req-17");
        Assert.Equal("7", unchanged.GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.Null, unchanged.GetProperty("attributes").GetProperty("groupCode").ValueKind);

        var refreshed = new GraphWriteRequest(JsonSerializer.SerializeToElement("ИУ5-32Б"), "7",
            "fresh-approval", [new GraphExpectedSource("doc-9", "4")]);
        using var applied = await client.PutAsJsonAsync("/objects/req-17/attributes/groupCode", refreshed);
        applied.EnsureSuccessStatusCode();
        var result = await client.GetFromJsonAsync<JsonElement>("/objects/req-17");
        Assert.Equal("8", result.GetProperty("version").GetString());
        Assert.Equal("ИУ5-32Б", result.GetProperty("attributes").GetProperty("groupCode").GetString());
    }
}
