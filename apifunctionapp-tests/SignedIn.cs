using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace ApiFunctionApp.Tests;

/// <summary>
/// A request as the functions receive one: with the principal header Easy Auth
/// builds from a validated token, naming the given test's partition as the
/// object id.
/// </summary>
internal static class SignedIn
{
    public static HttpRequest Request(string objectId, object? body = null)
    {
        var principal = JsonSerializer.Serialize(new { claims = new[] { new { typ = "oid", val = objectId } } });
        var context = new DefaultHttpContext();

        context.Request.Headers["X-MS-CLIENT-PRINCIPAL"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(principal));

        if (body is not null)
        {
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body));
        }

        return context.Request;
    }
}
