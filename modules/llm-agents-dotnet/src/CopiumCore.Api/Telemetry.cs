using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace CopiumCore.Api;

internal static class CopiumCoreTelemetry
{
    public const string ModelSource = "CopiumCore.Model";
    public static readonly ActivitySource Source = new("CopiumCore");

    public static IChatClient ObserveModel(IChatClient client) =>
        new OpenTelemetryChatClient(client, NullLogger.Instance, ModelSource)
        {
            EnableSensitiveData = false
        };
}
