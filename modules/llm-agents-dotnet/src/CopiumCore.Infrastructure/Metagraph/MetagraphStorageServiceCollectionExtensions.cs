using Microsoft.Extensions.DependencyInjection;

namespace CopiumCore.Infrastructure.Metagraph;

public static class MetagraphStorageServiceCollectionExtensions
{
    public static IHttpClientBuilder AddMetagraphStorage(this IServiceCollection services, Uri baseAddress,
        int maxResponseBytes = 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(baseAddress);
        if (!baseAddress.IsAbsoluteUri || (baseAddress.Scheme != Uri.UriSchemeHttp && baseAddress.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("The storage URL must be an absolute HTTP or HTTPS URL.", nameof(baseAddress));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        return services.AddHttpClient("MetagraphStorage", client => client.BaseAddress = baseAddress)
            .AddTypedClient((httpClient, _) => new MetagraphStorageClient(httpClient, maxResponseBytes));
    }
}
