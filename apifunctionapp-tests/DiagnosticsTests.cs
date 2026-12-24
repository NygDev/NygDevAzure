using System.Net;
using ApiFunctionApp.Gym;
using Microsoft.Azure.Cosmos;
using Xunit;

namespace ApiFunctionApp.Tests;

/// <summary>
/// What <see cref="CosmosDiagnosticsHandler"/> writes down, and what it leaves
/// out. Each test looks for its own document's id, since the class shares one
/// log.
/// </summary>
public sealed class DiagnosticsTests(CosmosFixture cosmos) : IClassFixture<CosmosFixture>, IDisposable
{
    private readonly string objectId = Guid.NewGuid().ToString();

    private GymStore Store => new(cosmos.Container);

    public void Dispose() => cosmos.Interceptor.Clear();

    [CosmosFact]
    public async Task Ordinary_answers_are_not_logged()
    {
        var before = cosmos.Diagnostics.Messages.Count;
        var date = new DateOnly(2026, 9, 3);

        // Created, a 409 inside the second Start, and a 404.
        await Store.CreateSessionAsync(objectId, date, null, null, null, [], default);
        await Store.CreateSessionAsync(objectId, date, null, null, null, [], default);
        Assert.Null(await Store.ReadSessionAsync(objectId, "session_2020-01-01", default));

        Assert.Equal([], cosmos.Diagnostics.Messages.Skip(before));
    }

    [CosmosFact]
    public async Task A_refused_call_is_logged_with_its_diagnostics()
    {
        // Refused by the emulator itself: a document whose partition key is
        // not the one the request names.
        using var stream = new MemoryStream("""{"id":"mismatched","objectId":"somebody-else"}"""u8.ToArray());
        using var response = await cosmos.Container.CreateItemStreamAsync(stream, new PartitionKey(objectId));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var logged = cosmos.Diagnostics.Messages.Last();

        Assert.Contains("400/", logged);
        Assert.Contains("Client Side Request Stats", logged);
    }

    [CosmosFact]
    public async Task A_throttled_call_keeps_its_sub_status()
    {
        cosmos.Interceptor.Answer(IsReadOf("session_throttled"), () =>
        {
            var throttled = new ResponseMessage(HttpStatusCode.TooManyRequests);
            throttled.Headers.Add("x-ms-substatus", "3200");
            return throttled;
        });

        var thrown = await Assert.ThrowsAsync<CosmosException>(
            () => Store.ReadSessionAsync(objectId, "session_throttled", default));

        Assert.Equal(3200, thrown.SubStatusCode);
        Assert.Contains(cosmos.Diagnostics.Messages, message => message.Contains("429/3200"));
    }

    [CosmosFact]
    public async Task A_slow_call_is_logged_although_it_succeeded()
    {
        cosmos.Interceptor.Before(IsReadOf("session_slow"), () => Task.Delay(TimeSpan.FromSeconds(1.1)));

        Assert.Null(await Store.ReadSessionAsync(objectId, "session_slow", default));

        Assert.Contains(cosmos.Diagnostics.Messages, message => message.Contains("session_slow"));
    }

    private static Func<RequestMessage, bool> IsReadOf(string id) =>
        request => request.Method == HttpMethod.Get
            && request.RequestUri.ToString().Contains(id, StringComparison.Ordinal);
}
