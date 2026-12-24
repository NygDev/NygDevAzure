using ApiFunctionApp.Gym;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// Custom exercises, read back through the list — the only read there is, and
/// what the edit screen fills its form from before sending the whole record
/// back.
/// </summary>
public sealed class CustomExerciseTests(CosmosFixture cosmos) : IClassFixture<CosmosFixture>
{
    // A partition of its own per test, as in the other test classes.
    private readonly string objectId = Guid.NewGuid().ToString();

    private GymStore Store => new(cosmos.Container);

    [CosmosFact]
    public async Task The_list_returns_every_field_that_was_saved()
    {
        await Store.CreateExerciseAsync(objectId, Described, default);

        AssertDescribed(Assert.Single(await Store.ListExercisesAsync(objectId, default)));
    }

    [CosmosFact]
    public async Task Saving_a_listed_exercise_back_loses_nothing()
    {
        await Store.CreateExerciseAsync(objectId, Described, default);

        var listed = Assert.Single(await Store.ListExercisesAsync(objectId, default));
        Assert.True(await Store.ReplaceExerciseAsync(objectId, listed with { Equipment = "Cable" }, default));

        var saved = Assert.Single(await Store.ListExercisesAsync(objectId, default));

        Assert.Equal("Cable", saved.Equipment);
        AssertDescribed(saved with { Equipment = Described.Equipment });
    }

    /// <summary>Every field set, so one the query leaves out cannot go unnoticed.</summary>
    private static readonly CustomExercise Described = new(
        "exercise_test",
        "Seal Row",
        "Dumbbell",
        "Back",
        ["Lats", "Rear Delts"],
        "Barbell Row",
        "row",
        ["Dumbbells", "Bench"],
        "per-hand",
        PerSide: true,
        ["Chest Supported Row"],
        ["Chest stays on the bench"]);

    /// <summary>
    /// Compared as the responses a client would get. The record's own equality
    /// compares its lists by reference.
    /// </summary>
    private static void AssertDescribed(CustomExercise exercise) =>
        Assert.Equivalent(Described.ToResponse(), exercise.ToResponse(), strict: true);
}
