using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Cms.Setup.Core;
using Cms.Shared.Enrollment;

namespace Cms.Setup;

internal enum CheckOutcome { Answers, NotAClubServer, NoAnswer }

/// <summary>
/// GET &lt;url&gt;/health: does a club server answer at this address? POST &lt;url&gt;/api/devices/enroll-proof: does it know
/// the enrollment code (Cms.Shared.Enrollment.EnrollProofCheck; only a nonce goes there, never the code)? No proxy: the
/// server is on the club network.
/// </summary>
internal static class ServerCheck
{
    public static async Task<EnrollProofResult> ProveCodeAsync(string url, string code, TimeSpan timeout)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = timeout };
        return await EnrollProofCheck.CheckAsync(http, url, code, CancellationToken.None).ConfigureAwait(false);
    }

    public static async Task<(CheckOutcome Outcome, HealthInfo? Info, string Detail)> CheckAsync(string url, TimeSpan timeout)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var http = new HttpClient(handler) { Timeout = timeout };
        try
        {
            using var response = await http.GetAsync(url.TrimEnd('/') + "/health").ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            var info = response.IsSuccessStatusCode ? HealthInfo.Parse(body) : null;
            if (info != null && info.IsHealthy) return (CheckOutcome.Answers, info, "");
            return (CheckOutcome.NotAClubServer, null, "HTTP " + (int)response.StatusCode);
        }
        catch (HttpRequestException ex) { return (CheckOutcome.NoAnswer, null, (ex.InnerException ?? ex).Message); }
        catch (TaskCanceledException) { return (CheckOutcome.NoAnswer, null, "no answer in " + timeout.TotalSeconds + " s"); }
        catch (InvalidOperationException ex) { return (CheckOutcome.NoAnswer, null, ex.Message); }
    }
}
