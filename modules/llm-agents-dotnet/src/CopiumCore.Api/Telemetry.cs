using System.Diagnostics;

namespace CopiumCore.Api;

internal static class CopiumCoreTelemetry
{
    public static readonly ActivitySource Source = new("CopiumCore");
}
