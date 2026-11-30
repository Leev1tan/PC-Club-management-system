using Cms.Shared.Discovery;

namespace Cms.Agent.Service;

/// <summary>
/// Discovers the CMS server on the local network via UDP broadcast: "CMS_DISCOVER" to port 5082, the server answers
/// "CMS_SERVER:{url}". The search itself is Cms.Shared.Discovery.LanDiscovery (also used by the setup program): it sends
/// to 255.255.255.255 and to the broadcast address of each network card, because Windows sends 255.255.255.255 on one
/// card only (a gaming PC with a VPN or Hyper-V card did not reach the server before).
/// </summary>
public static class ServerDiscovery
{
    /// <summary>The URL of the first server that answers in <paramref name="timeout"/>, or null.</summary>
    public static async Task<string?> DiscoverServerAsync(TimeSpan timeout, ILogger? logger = null)
    {
        logger?.LogInformation("Attempting to discover server via UDP broadcast...");
        var found = await LanDiscovery.FindAsync(timeout, firstOnly: true);
        if (found.Count == 0)
        {
            logger?.LogDebug("Discovery timed out after {Timeout}", timeout);
            return null;
        }
        logger?.LogInformation("Discovered server at {ServerUrl} from {RemoteAddress}", found[0].Url, found[0].From);
        return found[0].Url;
    }

    /// <summary>
    /// Attempts discovery multiple times with increasing timeouts.
    /// </summary>
    public static async Task<string?> DiscoverServerWithRetryAsync(int maxAttempts, ILogger? logger = null)
    {
        var baseTimeout = TimeSpan.FromSeconds(2);

        for (int i = 0; i < maxAttempts; i++)
        {
            var timeout = TimeSpan.FromSeconds(baseTimeout.TotalSeconds * (i + 1));
            logger?.LogInformation("Discovery attempt {Attempt}/{MaxAttempts} (timeout: {Timeout}s)",
                i + 1, maxAttempts, (int)timeout.TotalSeconds);

            var serverUrl = await DiscoverServerAsync(timeout, logger);
            if (serverUrl != null)
                return serverUrl;
        }

        logger?.LogWarning("Server discovery failed after {MaxAttempts} attempts", maxAttempts);
        return null;
    }
}
