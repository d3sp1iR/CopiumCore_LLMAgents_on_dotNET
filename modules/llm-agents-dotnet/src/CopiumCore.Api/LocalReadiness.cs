using CopiumCore.Infrastructure.Metagraph;

namespace CopiumCore.Api;

internal static class LocalReadiness
{
    public static async Task<IResult> CheckAsync(IConfiguration config, IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (!config.GetValue<bool>("CopiumCore:Demo") ||
            !config.GetValue<bool>("CopiumCore:UseLocalFixtureAgent"))
            return Unavailable("The local fixture profile is not enabled.");

        var storage = services.GetService<MetagraphStorageClient>();
        if (storage is null || services.GetService<IRunStore>() is null)
            return Unavailable("The local Storage client and SQLite run store are required.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var health = await storage.GetHealthAsync(timeout.Token);
            if (!string.Equals(health.Status, "Healthy", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(health.Engine, "CopiumCore.LocalFixture", StringComparison.Ordinal))
                return Unavailable("Expected the healthy CopiumCore local Storage fixture.");

            return Results.Ok(new { status = "ready", profile = "localFixture", revision = health.HeadRevision });
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidDataException)
        {
            return Unavailable("The local Storage fixture is unavailable.");
        }
    }

    private static IResult Unavailable(string reason) =>
        Results.Json(new { status = "notReady", reason }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
