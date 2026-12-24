using System.Text;
using System.Text.Json;
using ApiFunctionApp.Gym;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// Creating a block or a day template twice under one client-chosen id, which
/// is what a client does when the first answer never arrived. Through the
/// functions, so the id is read off the body the way a client sends it.
/// </summary>
public sealed class CreateRetryTests(CosmosFixture cosmos) : IClassFixture<CosmosFixture>, IDisposable
{
    /// <summary><c>GymLimits.MaxTemplatesPerUser</c>, which is internal to the app.</summary>
    private const int MaxTemplates = 50;

    // A partition of its own per test, as in the other test classes.
    private readonly string objectId = Guid.NewGuid().ToString();

    private GymStore Store => new(cosmos.Container);

    public void Dispose() => cosmos.Interceptor.Clear();

    [CosmosFact]
    public async Task A_block_created_twice_under_one_id_is_one_block()
    {
        var id = NewUlid(DateTimeOffset.UtcNow);

        Assert.Equal(id, await CreatedBlockAsync(id));
        Assert.Equal(id, await CreatedBlockAsync(id));

        var block = Assert.Single(await Store.ListMesocyclesAsync(objectId, default));

        Assert.Equal(id, block.Block.Id);
        Assert.True(block.IsCurrent);
    }

    [CosmosFact]
    public async Task A_resent_create_leaves_a_later_switch_alone()
    {
        var id = NewUlid(DateTimeOffset.UtcNow);

        await CreatedBlockAsync(id);
        var other = await CreatedBlockAsync(NewUlid(DateTimeOffset.UtcNow));
        await CreatedBlockAsync(id);

        Assert.Equal(other, await Store.ReadCurrentMesoIdAsync(objectId, default));
    }

    [CosmosFact]
    public async Task A_block_deleted_between_the_conflict_and_the_read_is_created_again()
    {
        var id = NewUlid(DateTimeOffset.UtcNow);

        await CreatedBlockAsync(id);

        cosmos.Interceptor.Before(
            request => request.Method == HttpMethod.Get
                && request.RequestUri.ToString().Contains($"meso_{id}", StringComparison.Ordinal),
            async () => await cosmos.Container.DeleteItemStreamAsync(
                $"meso_{id}",
                new Microsoft.Azure.Cosmos.PartitionKey(objectId)));

        Assert.Equal(id, await CreatedBlockAsync(id));
        Assert.NotNull(await Store.ReadMesocycleAsync(objectId, id, default));
    }

    [CosmosFact]
    public async Task Without_an_id_the_api_mints_one_it_would_accept_back()
    {
        var minted = await CreatedBlockAsync(id: null);

        Assert.Equal(minted, await CreatedBlockAsync(minted));
        Assert.Single(await Store.ListMesocyclesAsync(objectId, default));
    }

    [CosmosFact]
    public async Task A_template_saved_twice_under_one_id_is_one_template()
    {
        var id = "template_" + NewUlid(DateTimeOffset.UtcNow);

        Assert.Equal(id, await SavedTemplateAsync(id));
        Assert.Equal(id, await SavedTemplateAsync(id));

        Assert.Equal(id, Assert.Single(await Store.ListTemplatesAsync(objectId, default)).Id);
    }

    [CosmosFact]
    public async Task The_template_that_filled_the_cap_is_still_found_when_resent()
    {
        for (var i = 1; i < MaxTemplates; i++)
        {
            await SavedTemplateAsync(id: null);
        }

        var last = "template_" + NewUlid(DateTimeOffset.UtcNow);

        Assert.Equal(last, await SavedTemplateAsync(last));
        Assert.Equal(last, await SavedTemplateAsync(last));

        // One more, under an id of its own, is still refused.
        Assert.Equal(409, (await SaveTemplateAsync("template_" + NewUlid(DateTimeOffset.UtcNow))).StatusCode);
    }

    [CosmosFact]
    public async Task An_id_the_api_would_not_have_minted_is_refused()
    {
        var now = DateTimeOffset.UtcNow;

        string[] refused =
        [
            "block-1",
            NewUlid(now).ToUpperInvariant(),
            NewUlid(now)[..25],
            NewUlid(now.AddYears(1)),
            NewUlid(now.AddDays(-2)),
        ];

        foreach (var id in refused)
        {
            Assert.Equal(400, (await CreateBlockAsync(id)).StatusCode);
            Assert.Equal(400, (await SaveTemplateAsync("template_" + id)).StatusCode);
        }

        // A template's id carries its prefix; a block's does not.
        Assert.Equal(400, (await SaveTemplateAsync(NewUlid(now))).StatusCode);
        Assert.Empty(await Store.ListMesocyclesAsync(objectId, default));
    }

    private async Task<string> CreatedBlockAsync(string? id) =>
        CreatedId(await CreateBlockAsync(id), "mesocycle");

    private async Task<string> SavedTemplateAsync(string? id) =>
        CreatedId(await SaveTemplateAsync(id), "template");

    private async Task<ObjectResult> CreateBlockAsync(string? id) =>
        Assert.IsType<ObjectResult>(
            await new GymMesocycles(Store, NullLogger<GymMesocycles>.Instance)
                .Create(Request(new { id, name = "Block", weeks = 5, days = new[] { "Upper", "Lower" } }), default));

    private async Task<ObjectResult> SaveTemplateAsync(string? id) =>
        Assert.IsType<ObjectResult>(
            await new GymTemplates(Store, NullLogger<GymTemplates>.Instance)
                .Create(
                    Request(new { id, name = "Push", plan = new[] { new { exerciseName = "Bench Press", sets = 4 } } }),
                    default));

    private static string CreatedId(ObjectResult result, string property)
    {
        Assert.Equal(201, result.StatusCode);

        return JsonSerializer.SerializeToElement(result.Value)
            .GetProperty(property)
            .GetProperty("id")
            .GetString()!;
    }

    private HttpRequest Request(object body)
    {
        var principal = JsonSerializer.Serialize(new { claims = new[] { new { typ = "oid", val = objectId } } });
        var context = new DefaultHttpContext();

        context.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(principal));
        context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));

        return context.Request;
    }

    /// <summary>
    /// A ULID made the way the front ends make one — a character at a time,
    /// rather than by the API's own encoder, so the two are checked against
    /// each other.
    /// </summary>
    private static string NewUlid(DateTimeOffset at)
    {
        const string alphabet = "0123456789abcdefghjkmnpqrstvwxyz";

        var time = at.ToUnixTimeMilliseconds();
        var id = new char[26];

        for (var i = 9; i >= 0; i--)
        {
            id[i] = alphabet[(int)(time % 32)];
            time /= 32;
        }

        for (var i = 10; i < id.Length; i++)
        {
            id[i] = alphabet[Random.Shared.Next(32)];
        }

        return new string(id);
    }
}
