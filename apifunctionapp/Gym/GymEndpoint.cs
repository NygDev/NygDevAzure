using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging;

namespace ApiFunctionApp.Gym;

/// <summary>
/// The gate and the failure handling every gym endpoint shares.
///
/// Two things are true of every one of them: the caller has to be signed in
/// before a line of the body runs, and the client is a browser. The first is
/// why every endpoint goes through <see cref="RunAsync"/> rather than reading
/// the principal itself — one gate in one place, so a new endpoint cannot be
/// written that quietly skips it. The second is why failures here are JSON with
/// a machine-readable code rather than prose: they are read by a front end
/// deciding whether to retry, resync or show a message.
/// </summary>
internal static class GymEndpoint
{
    /// <summary>
    /// How long a request may spend in Cosmos before it is abandoned.
    ///
    /// Everything here is a point read, a point write or a single-partition
    /// query over at most 48 small documents, so a call that has spent ten
    /// seconds is not slow — it is a throttled account or a cold connection
    /// that is not coming back inside a phone's patience. Giving up here is
    /// what turns that into an answer the client can act on instead of a
    /// browser-side timeout with nothing in it.
    /// </summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Resolves the caller, runs the endpoint, and turns anything that goes
    /// wrong underneath into a response that says what.
    /// </summary>
    public static async Task<IActionResult> RunAsync(
        HttpRequest request,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<string, CancellationToken, Task<IActionResult>> body)
    {
        if (!GymPrincipal.TryResolve(request, out var objectId, out var problem))
        {
            // Warning rather than error, because locally — func start with no
            // GYM_LOCAL_OBJECT_ID — it is ordinary. In Azure an expired token
            // never gets here: Easy Auth answers it with its own 401 first, so
            // seeing this there means the platform gate is off.
            logger.LogWarning("A gym request arrived without a usable principal.");

            return Failure(HttpStatusCode.Unauthorized, "not_signed_in", problem);
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Budget);

        try
        {
            return await body(objectId, budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // With the exception: the SDK's own cancellation carries the
            // request's diagnostics, which is where a throttle that outlasted
            // the budget says so.
            logger.LogError(ex, "A gym request did not finish inside {Budget} seconds.", Budget.TotalSeconds);

            return Failure(
                HttpStatusCode.ServiceUnavailable,
                "timed_out",
                $"The request did not finish within {Budget.TotalSeconds:0} seconds and was abandoned. "
                + "Nothing here takes that long when the account is healthy, so this is throttling or a "
                + "cold start rather than the size of the request. Every write in this API is safe to "
                + "retry — the guarded ones answer 'already recorded' rather than duplicating, and "
                + "creating a block or a template finds the first one when it is sent with the same 'id'.");
        }
        catch (CosmosException ex)
        {
            logger.LogError(ex, "Cosmos returned {Status} for a gym request.", ex.StatusCode);

            var hint = ex.StatusCode switch
            {
                HttpStatusCode.Forbidden =>
                    "id-nygdev-api needs data-plane read/write on db/gym in nygdev-cosmos-db. Terraform "
                    + "grants it on exactly that container in terraform/consumption.tf, so a 403 here "
                    + "means the assignment is missing.",
                HttpStatusCode.NotFound =>
                    "db/gym is missing on nygdev-cosmos-db. Terraform holds the container in "
                    + "terraform/db.tf.",
                HttpStatusCode.BadRequest =>
                    "Cosmos refused the operation itself. If this is a query, the likely causes are a "
                    + "filter on a path the container's indexing policy does not cover — it is opt-in, "
                    + "and adding a path is a terraform change in terraform/db.tf — or a property named "
                    + "with a reserved word (group, value, top, …) reached as c.name rather than "
                    + "c[\"name\"]. This response's 'detail' field is Cosmos's own message and "
                    + "names which.",
                HttpStatusCode.TooManyRequests =>
                    "The account is throttling and the SDK's retries did not outlast it. db is "
                    + "autoscaled to at most 1000 RU/s, shared by primary and gym.",
                _ => "The container is db/gym on nygdev-cosmos-db.",
            };

            return Failure(
                HttpStatusCode.BadGateway,
                "storage_error",
                $"Cosmos returned {(int)ex.StatusCode}. {hint}",
                ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            // A stored document that does not match the shape this code writes
            // — see GymDocument. Not the caller's fault and not retryable, so
            // it is a 500 that names the field rather than an empty one.
            logger.LogError(ex, "A document in db/gym could not be read.");

            return Failure(HttpStatusCode.InternalServerError, "unreadable_document", ex.Message);
        }
    }

    /// <summary>
    /// Parses the request body and hands its root object to
    /// <paramref name="handle"/>, or answers 400 with what is wrong with it.
    ///
    /// The document is disposed when <paramref name="handle"/> finishes, and a
    /// JsonElement is a view onto it — so everything wanted from the body is
    /// read inside the callback, which is where the request readers already do
    /// it.
    /// </summary>
    public static async Task<IActionResult> WithBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken,
        Func<JsonElement, Task<IActionResult>> handle)
    {
        JsonDocument document;

        try
        {
            document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException ex)
        {
            return Failure(
                HttpStatusCode.BadRequest,
                "invalid_json",
                $"The body is not valid JSON. {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Failure(
                    HttpStatusCode.BadRequest,
                    "invalid_json",
                    $"The body is {document.RootElement.ValueKind}, not a JSON object.");
            }

            return await handle(document.RootElement);
        }
    }

    /// <summary>A rejected request, in a shape a front end can branch on.</summary>
    public static IActionResult Failure(
        HttpStatusCode status,
        string error,
        string message,
        string? detail = null) =>
        new ObjectResult(new
        {
            ok = false,
            error,
            message,
            detail,
        })
        {
            StatusCode = (int)status,
        };

    /// <summary>A rejected request body — always a 400, always with the reason
    /// the validator produced.</summary>
    public static IActionResult Invalid(string message) =>
        Failure(HttpStatusCode.BadRequest, "invalid_request", message);
}
