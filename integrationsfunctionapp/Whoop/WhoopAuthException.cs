using System.Net;

namespace ApiFunctionApp.Whoop;

/// <summary>
/// A WHOOP OAuth or API call that came back with something other than success.
/// Carries the upstream status, and whether it was a token grant that got it,
/// so the endpoints can tell "the stored refresh token is no longer good — go
/// re-authorize" apart from "WHOOP is down".
/// </summary>
public sealed class WhoopAuthException(
    string message,
    HttpStatusCode statusCode,
    string? responseBody = null,
    bool duringGrant = false)
    : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    public string? ResponseBody { get; } = responseBody;

    /// <summary>
    /// True when WHOOP rejected the credentials themselves rather than
    /// failing to answer — the stored refresh token is spent, revoked or
    /// still the placeholder, and only a fresh trip through
    /// <c>/api/whoop/authorize</c> fixes it.
    ///
    /// A 400 means that only from the token endpoint, where it is
    /// <c>invalid_grant</c>. From the data API it is WHOOP refusing the request
    /// itself — most likely a backfill cursor it no longer accepts, which
    /// <c>/api/whoop/sync?reset=true</c> clears and consenting again does not.
    /// </summary>
    public bool NeedsReauthorization =>
        StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
        || (duringGrant && StatusCode is HttpStatusCode.BadRequest);
}
