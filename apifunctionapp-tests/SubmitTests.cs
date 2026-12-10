using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApiFunctionApp.Gym;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// Submit through the function rather than the store, for what it does after
/// the session is submitted. Planning the day and recording what was lifted
/// are downstream of a submit that has already landed, so a failure in either
/// is logged and must not turn that submit into an error: a client told its
/// workout failed to submit would keep resending one that did not.
/// </summary>
public sealed class SubmitTests(CosmosFixture cosmos) : IClassFixture<CosmosFixture>, IDisposable
{
    private static readonly DateOnly Day = new(2026, 9, 3);

    // A partition of its own per test, as in the other test classes.
    private readonly string objectId = Guid.NewGuid().ToString();

    private GymStore Store => new(cosmos.Container);

    public void Dispose() => cosmos.Interceptor.Clear();

    [CosmosFact]
    public async Task The_first_workout_on_an_empty_day_plans_it()
    {
        var mesoId = await NewBlockAsync();
        var sessionId = await LoggedSessionAsync(mesoId);

        var answer = await SubmitAsync(sessionId);

        Assert.True(answer.GetProperty("planned").GetBoolean());

        var meso = await Store.ReadMesocycleAsync(objectId, mesoId, default);

        Assert.Equal("Bench Press", Assert.Single(meso!.Days[0].Plan).ExerciseName);
    }

    [CosmosFact]
    public async Task An_unreadable_block_leaves_the_day_unplanned_and_the_submit_answered()
    {
        var mesoId = await NewBlockAsync();
        var sessionId = await LoggedSessionAsync(mesoId);

        // The block rewritten by something else, in a shape this code cannot
        // read. The submit itself does not need to read it; planning does.
        var block = JsonNode.Parse((await cosmos.ReadRawAsync(objectId, $"meso_{mesoId}"))!)!.AsObject();
        block["weeks"] = "eight";
        await cosmos.UpsertRawAsync(objectId, block.ToJsonString());

        var answer = await SubmitAsync(sessionId);

        Assert.False(answer.GetProperty("planned").GetBoolean());
        Assert.Equal(
            GymSession.Submitted,
            (await Store.ReadSessionAsync(objectId, sessionId, default))!.Status);
    }

    private async Task<string> NewBlockAsync() =>
        (await Store.CreateMesocycleAsync(objectId, "Test block", 8, [new MesoDay(0, "Upper", [])], default)).Id;

    /// <summary>
    /// A draft on day 0 of week 1 with one set logged in it. Started through
    /// the store, so the block counts it; the set is written into the document
    /// rather than through <see cref="GymStore.AppendSetAsync"/>, whose filter
    /// predicate the vNext emulator has refused (see README.md).
    /// </summary>
    private async Task<string> LoggedSessionAsync(string mesoId)
    {
        var created = await Store.CreateSessionAsync(
            objectId,
            Day,
            mesoId,
            1,
            0,
            [new SessionEntry("Bench Press", [])],
            default);

        var sessionId = created.Session!.Id;
        var session = JsonNode.Parse((await cosmos.ReadRawAsync(objectId, sessionId))!)!.AsObject();

        session["entries"]![0]!["sets"] = new JsonArray(new JsonObject { ["weightKg"] = 60, ["reps"] = 8 });
        await cosmos.UpsertRawAsync(objectId, session.ToJsonString());

        return sessionId;
    }

    /// <summary>
    /// The function's answer, which has to be a 200 — anything else fails the
    /// test with what it was.
    /// </summary>
    private async Task<JsonElement> SubmitAsync(string sessionId)
    {
        var functions = new GymWorkouts(Store, NullLogger<GymWorkouts>.Instance);

        var result = await functions.Submit(SignedInRequest(), sessionId, default);

        var ok = Assert.IsType<OkObjectResult>(result);

        return JsonSerializer.SerializeToElement(ok.Value);
    }

    /// <summary>
    /// A request carrying the principal Easy Auth would have built: the same
    /// header, with this test's partition as the object id.
    /// </summary>
    private HttpRequest SignedInRequest()
    {
        var principal = JsonSerializer.Serialize(new { claims = new[] { new { typ = "oid", val = objectId } } });
        var context = new DefaultHttpContext();

        context.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(principal));

        return context.Request;
    }
}
