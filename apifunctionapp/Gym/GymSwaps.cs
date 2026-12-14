using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace ApiFunctionApp.Gym;

/// <summary>
/// The user's own swaps: for an exercise, what they go to when it is taken,
/// best first. The swap sheet lists them above the library's hand-picked
/// alternatives and above everything it works out for itself.
///
/// One route, and it writes; the list rides along on both block reads, as the
/// favourites do. Nothing here is the swap itself — that is
/// <c>POST /gym/workouts/{id}/entries/swap</c>, which writes a session. This is
/// only what the sheet offers first. See <see cref="SwapPreference"/>.
/// </summary>
public class GymSwaps(GymStore store, ILogger<GymSwaps> logger)
{
    /// <summary>
    /// Replaces every swap list. The body is the whole set; the answer echoes
    /// it back as stored.
    /// </summary>
    [Function("GymSwapsReplace")]
    public Task<IActionResult> Replace(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "gym/swaps")] HttpRequest request,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, (objectId, token) =>
            GymEndpoint.WithBodyAsync(request, token, async body =>
            {
                if (!GymRequests.TryReadSwaps(body, out var swaps, out var error))
                {
                    return GymEndpoint.Invalid(error);
                }

                await store.SetSwapsAsync(objectId, swaps, token);

                return new OkObjectResult(new { ok = true, swaps = swaps.Select(swap => swap.ToResponse()).ToArray() });
            }));
}
