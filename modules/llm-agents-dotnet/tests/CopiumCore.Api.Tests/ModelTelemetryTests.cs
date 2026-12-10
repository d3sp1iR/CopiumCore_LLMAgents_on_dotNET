using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CopiumCore.Api.Tests;

public sealed class ModelTelemetryTests
{
    [Fact]
    public async Task LocalModelReportsUsageWithoutRawMessageContent()
    {
        const string marker = "PRIVATE-SYNTHETIC-MESSAGE-1763";
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "CopiumCore.Model",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        await using var model = WebApplication.CreateBuilder().Build();
        model.Urls.Add("http://127.0.0.1:0");
        model.MapPost("/api/chat", () => Results.Json(new
        {
            model = "local-usage-test",
            message = new { role = "assistant", content = marker },
            done = true,
            done_reason = "stop",
            prompt_eval_count = 9,
            eval_count = 4
        }));
        await model.StartAsync();
        var address = model.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        await using var api = ApiApp.Build(["--CopiumCore:Demo=true", "--CopiumCore:UseLocalModel=true",
            $"--Ollama:Url={address}", "--Ollama:Model=local-usage-test"]);
        var client = api.Services.GetRequiredService<IChatClient>();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, marker)]);
        Assert.Equal(marker, response.Text);

        var span = Assert.Single(activities);
        Assert.Equal(9L, Convert.ToInt64(span.GetTagItem("gen_ai.usage.input_tokens")));
        Assert.Equal(4L, Convert.ToInt64(span.GetTagItem("gen_ai.usage.output_tokens")));
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(span.TagObjects));
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(span.Events));
    }
}
