using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace ApiFunctionApp;

/// <summary>
/// Logs the SDK's own diagnostics for a Cosmos call that failed or was slow.
///
/// The stream APIs this app uses report failure as a status code, and the
/// CosmosException the stores raise from it cannot carry diagnostics: the
/// public constructor has nowhere to put them. They are the only record of
/// what the SDK did — how often it was throttled and how long it waited, which
/// address answered, what the call cost — so they are written here, where the
/// response still has them.
///
/// It sits above the SDK's retries, so it sees each call once, after they are
/// spent: a throttled call that recovered quickly is not logged, and one that
/// waited long enough to notice is, with every 429 in its diagnostics.
/// Everything else is silent. The Log Analytics workspace is capped at 0.1 GB
/// a day, and an ordinary set-tap has nothing to say.
///
/// The same file is in apifunctionapp and integrationsfunctionapp, which share
/// no project; change both.
/// </summary>
public sealed class CosmosDiagnosticsHandler(ILogger<CosmosDiagnosticsHandler> logger) : RequestHandler
{
    /// <summary>
    /// Slower than anything here is on a warm client, retries aside: every
    /// call is a point operation, a small batch or a one-partition query.
    /// </summary>
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(1);

    public override async Task<ResponseMessage> SendAsync(
        RequestMessage request,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var response = await base.SendAsync(request, cancellationToken);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var subStatus = SubStatus(response.Headers);

        if (elapsed >= Slow || !IsOrdinary(response, subStatus))
        {
            logger.LogWarning(
                "Cosmos answered {Method} {Uri} with {Status}/{SubStatus} in {Elapsed:0} ms for "
                + "{RequestCharge} RU. Diagnostics: {Diagnostics}",
                request.Method,
                request.RequestUri,
                (int)response.StatusCode,
                subStatus,
                elapsed.TotalMilliseconds,
                response.Headers.RequestCharge,
                response.Diagnostics);
        }

        return response;
    }

    /// <summary>
    /// The sub-status Cosmos qualified an answer with, or 0. It is what tells
    /// one 404 or 429 from another.
    /// </summary>
    public static int SubStatus(Headers headers) =>
        int.TryParse(headers["x-ms-substatus"], NumberStyles.None, CultureInfo.InvariantCulture, out var subStatus)
            ? subStatus
            : 0;

    /// <summary>
    /// Success, and the refusals the stores ask for on purpose: a document
    /// that is not there, an id already taken, a guard that no longer holds. A
    /// 404 with a sub-status is not one of them — that is a missing container
    /// or a replica behind the session, not a missing document.
    /// </summary>
    private static bool IsOrdinary(ResponseMessage response, int subStatus) =>
        response.IsSuccessStatusCode
        || response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed
        || (response.StatusCode == HttpStatusCode.NotFound && subStatus == 0);
}
