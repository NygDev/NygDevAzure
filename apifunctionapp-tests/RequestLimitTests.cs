using System.Text.Json;
using ApiFunctionApp.Gym;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// The lists a client sends whole, past their caps. Each is refused on its
/// length alone, before its entries are read: checking them for duplicates
/// compares every one with every one before it. So the lists here are all
/// duplicates, and the answer still has to be about how many there are.
///
/// Nothing reaches the store, so these run without an emulator.
/// </summary>
public sealed class RequestLimitTests
{
    private readonly string objectId = Guid.NewGuid().ToString();

    private static GymStore Unused => new(null!);

    [Fact]
    public async Task Too_many_gyms_are_refused_on_the_count()
    {
        var gyms = Enumerable.Repeat(new { name = "Home", has = Array.Empty<string>() }, 11);

        var result = await new GymGyms(Unused, NullLogger<GymGyms>.Instance)
            .Replace(SignedIn.Request(objectId, new { gyms }), TestContext.Current.CancellationToken);

        Assert.Equal("'gyms' has 11 entries, over the 10 allowed.", RefusalOf(result));
    }

    [Fact]
    public async Task Too_many_swaps_are_refused_on_the_count()
    {
        var swaps = Enumerable.Repeat(new { exerciseName = "Squat", to = new[] { "Leg Press" } }, 101);

        var result = await new GymSwaps(Unused, NullLogger<GymSwaps>.Instance)
            .Replace(SignedIn.Request(objectId, new { swaps }), TestContext.Current.CancellationToken);

        Assert.Equal("'swaps' has 101 exercises, over the 100 allowed.", RefusalOf(result));
    }

    private static string RefusalOf(IActionResult result)
    {
        var refusal = Assert.IsType<ObjectResult>(result);

        Assert.Equal(400, refusal.StatusCode);

        return JsonSerializer.SerializeToElement(refusal.Value).GetProperty("message").GetString()!;
    }
}
