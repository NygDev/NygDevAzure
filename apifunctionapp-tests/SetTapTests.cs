using System.Text.Json;
using ApiFunctionApp.Gym;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// The hot path: logging a set, taking one back, and adding an exercise. Each
/// is one patch under a filter predicate on the count the client last saw, and
/// that count is the whole answer to a lost response — so what matters here is
/// the second time a request arrives, and the one sent from an old screen.
/// </summary>
public sealed class SetTapTests(CosmosFixture cosmos) : IClassFixture<CosmosFixture>, IDisposable
{
    private static readonly DateOnly Day = new(2026, 9, 3);

    private static readonly WorkSet First = new(100, 5, 8);
    private static readonly WorkSet Second = new(102.5, 4, null);

    // A partition of its own per test, as in the other test classes.
    private readonly string objectId = Guid.NewGuid().ToString();

    private GymStore Store => new(cosmos.Container);

    public void Dispose() => cosmos.Interceptor.Clear();

    [CosmosFact]
    public async Task Taps_land_in_the_order_they_were_made()
    {
        var sessionId = await SessionAsync("Squat", "Bench Press");

        Assert.Equal(PatchOutcome.Applied, await TapAsync(sessionId, 0, 0, First));
        Assert.Equal(PatchOutcome.Applied, await TapAsync(sessionId, 0, 1, Second));
        Assert.Equal(PatchOutcome.Applied, await TapAsync(sessionId, 1, 0, Second));

        var entries = (await ReadAsync(sessionId)).Entries;

        Assert.Equal([First, Second], entries[0].Sets);
        Assert.Equal([Second], entries[1].Sets);
    }

    [CosmosFact]
    public async Task A_set_that_was_not_rated_is_stored_without_an_rpe()
    {
        var sessionId = await SessionAsync("Squat");

        await TapAsync(sessionId, 0, 0, First);
        await TapAsync(sessionId, 0, 1, Second);

        using var document = JsonDocument.Parse((await cosmos.ReadRawAsync(objectId, sessionId))!);
        var sets = document.RootElement.GetProperty("entries")[0].GetProperty("sets");

        Assert.True(sets[0].TryGetProperty("rpe", out _));
        Assert.False(sets[1].TryGetProperty("rpe", out _));
    }

    [CosmosFact]
    public async Task The_same_tap_sent_again_is_recorded_once()
    {
        var sessionId = await SessionAsync("Squat");
        await TapAsync(sessionId, 0, 0, First);

        Assert.Equal(PatchOutcome.Applied, await TapAsync(sessionId, 0, 1, Second));
        Assert.Equal(PatchOutcome.AlreadyApplied(2), await TapAsync(sessionId, 0, 1, Second));

        Assert.Equal([First, Second], (await ReadAsync(sessionId)).Entries[0].Sets);
    }

    [CosmosFact]
    public async Task A_tap_from_an_old_screen_is_refused_with_the_real_count()
    {
        var sessionId = await SessionAsync("Squat");
        await TapAsync(sessionId, 0, 0, First);
        await TapAsync(sessionId, 0, 1, First);

        // The third set from a screen that has seen none of them, and the
        // second from one that has seen the first but holds a different lift.
        Assert.Equal(PatchOutcome.Conflict(2), await TapAsync(sessionId, 0, 0, Second));
        Assert.Equal(PatchOutcome.Conflict(2), await TapAsync(sessionId, 0, 1, Second));

        Assert.Equal([First, First], (await ReadAsync(sessionId)).Entries[0].Sets);
    }

    [CosmosFact]
    public async Task Two_phones_tapping_at_once_cannot_both_be_the_first_set()
    {
        var sessionId = await SessionAsync("Squat");

        // The other phone's set lands while this one's request is on its way.
        cosmos.Interceptor.Before(Interceptor.IsPatch, () => TapAsync(sessionId, 0, 0, First));

        Assert.Equal(PatchOutcome.Conflict(1), await TapAsync(sessionId, 0, 0, Second));
        Assert.Equal([First], (await ReadAsync(sessionId)).Entries[0].Sets);
    }

    [CosmosFact]
    public async Task A_tap_with_nothing_to_land_on_says_what_is_missing()
    {
        var sessionId = await SessionAsync("Squat");

        Assert.Equal(PatchOutcome.EntryNotFound(1), await TapAsync(sessionId, 1, 0, First));
        Assert.Equal(PatchOutcome.SessionNotFound, await TapAsync("session_2026-09-04", 0, 0, First));
    }

    [CosmosFact]
    public async Task Taking_a_set_back_twice_takes_back_one()
    {
        var sessionId = await SessionAsync("Squat");
        await TapAsync(sessionId, 0, 0, First);
        await TapAsync(sessionId, 0, 1, Second);
        await TapAsync(sessionId, 0, 2, First);

        Assert.Equal(PatchOutcome.Applied, await Store.RemoveSetAsync(objectId, sessionId, 0, 1, 3, default));
        Assert.Equal(PatchOutcome.AlreadyApplied(2), await Store.RemoveSetAsync(objectId, sessionId, 0, 1, 3, default));

        Assert.Equal([First, First], (await ReadAsync(sessionId)).Entries[0].Sets);
    }

    [CosmosFact]
    public async Task Taking_a_set_back_from_an_old_screen_is_refused()
    {
        var sessionId = await SessionAsync("Squat");
        await TapAsync(sessionId, 0, 0, First);
        await TapAsync(sessionId, 0, 1, Second);
        await TapAsync(sessionId, 0, 2, First);

        Assert.Equal(PatchOutcome.Conflict(3), await Store.RemoveSetAsync(objectId, sessionId, 0, 0, 1, default));
        Assert.Equal(PatchOutcome.EntryNotFound(1), await Store.RemoveSetAsync(objectId, sessionId, 4, 0, 1, default));

        Assert.Equal(3, (await ReadAsync(sessionId)).Entries[0].Sets.Count);
    }

    [CosmosFact]
    public async Task An_exercise_added_twice_is_added_once()
    {
        var sessionId = await SessionAsync("Squat");

        Assert.Equal(
            PatchOutcome.Applied,
            await Store.AppendEntryAsync(objectId, sessionId, 1, "Bench Press", default));
        Assert.Equal(
            PatchOutcome.AlreadyApplied(2),
            await Store.AppendEntryAsync(objectId, sessionId, 1, "Bench Press", default));
        Assert.Equal(
            PatchOutcome.Conflict(2),
            await Store.AppendEntryAsync(objectId, sessionId, 1, "Deadlift", default));

        // And it is there to log against, which is what the picker is for.
        Assert.Equal(PatchOutcome.Applied, await TapAsync(sessionId, 1, 0, First));

        var entries = (await ReadAsync(sessionId)).Entries;

        Assert.Equal(["Squat", "Bench Press"], entries.Select(entry => entry.ExerciseName));
        Assert.Equal([First], entries[1].Sets);
    }

    /// <summary>
    /// The same thing as a client sees it. A retry has to come back as a 200:
    /// both front ends treat anything else as a set that was not saved.
    /// </summary>
    [CosmosFact]
    public async Task A_retried_tap_is_answered_as_a_success_and_a_stale_one_as_a_mismatch()
    {
        var sessionId = await SessionAsync("Squat");

        var first = await LogAsync(sessionId, new { entryIndex = 0, expectedSetCount = 0, weightKg = 100, reps = 5 });
        var retry = await LogAsync(sessionId, new { entryIndex = 0, expectedSetCount = 0, weightKg = 100, reps = 5 });
        var stale = await LogAsync(sessionId, new { entryIndex = 0, expectedSetCount = 0, weightKg = 90, reps = 5 });

        Assert.Equal(200, first.Status);
        Assert.False(first.Answer.GetProperty("alreadyRecorded").GetBoolean());

        Assert.Equal(200, retry.Status);
        Assert.True(retry.Answer.GetProperty("alreadyRecorded").GetBoolean());
        Assert.Equal(1, retry.Answer.GetProperty("setCount").GetInt32());

        Assert.Equal(409, stale.Status);
        Assert.Equal("count_mismatch", stale.Answer.GetProperty("error").GetString());
    }

    private Task<PatchOutcome> TapAsync(string sessionId, int entryIndex, int expectedSetCount, WorkSet set) =>
        Store.AppendSetAsync(objectId, sessionId, entryIndex, expectedSetCount, set, default);

    private async Task<GymSession> ReadAsync(string sessionId) =>
        (await Store.ReadSessionAsync(objectId, sessionId, default))!;

    private async Task<string> SessionAsync(params string[] exercises) =>
        (await Store.CreateSessionAsync(
            objectId,
            Day,
            mesoId: null,
            week: null,
            dayIndex: null,
            exercises.Select(name => new SessionEntry(name, [])).ToArray(),
            default)).Session!.Id;

    private async Task<(int? Status, JsonElement Answer)> LogAsync(string sessionId, object body)
    {
        // OkObjectResult is an ObjectResult too, with its 200 already set.
        var result = Assert.IsAssignableFrom<ObjectResult>(
            await new GymSets(Store, NullLogger<GymSets>.Instance)
                .LogSet(SignedIn.Request(objectId, body), sessionId, default));

        return (result.StatusCode, JsonSerializer.SerializeToElement(result.Value));
    }
}
