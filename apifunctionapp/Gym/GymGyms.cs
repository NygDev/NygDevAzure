using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace ApiFunctionApp.Gym;

/// <summary>
/// The gyms a user trains at, and the kit each one has — what the logger's
/// picker and swap sheet filter to when you say you are there.
///
/// One route, and it writes, as favourites have. The list is read where the
/// pickers already read — <c>GET /gym/mesocycles/current</c> for the logger and
/// <c>GET /gym/mesocycles</c> for the planner both carry <c>gyms</c> — so
/// neither app spends a call on it. Which gym you are standing in is not here:
/// that is a fact about the phone at this moment, so the phone keeps it.
///
/// See <see cref="SavedGym"/> for why the kit words are not checked.
/// </summary>
public class GymGyms(GymStore store, ILogger<GymGyms> logger)
{
    /// <summary>
    /// Replaces the saved gyms. The body is the whole list, in the order to
    /// keep it; the answer echoes it back as stored.
    /// </summary>
    [Function("GymGymsReplace")]
    public Task<IActionResult> Replace(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "gym/gyms")] HttpRequest request,
        CancellationToken cancellationToken) =>
        GymEndpoint.RunAsync(request, logger, cancellationToken, (objectId, token) =>
            GymEndpoint.WithBodyAsync(request, token, async body =>
            {
                if (!GymRequests.TryReadGyms(body, out var gyms, out var error))
                {
                    return GymEndpoint.Invalid(error);
                }

                await store.SetGymsAsync(objectId, gyms, token);

                return new OkObjectResult(new { ok = true, gyms = gyms.Select(gym => gym.ToResponse()).ToArray() });
            }));
}
