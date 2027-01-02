using System.Net;
using System.Net.Http.Json;
using System.Web;
using ApiFunctionApp.Whoop;
using Azure;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IntegrationsFunctionApp.Tests;

/// <summary>
/// The refresh token's one rule: WHOOP kills it the moment it is used, so
/// whatever comes back has to reach the vault. Losing one means a person at the
/// consent screen before anything syncs again.
/// </summary>
public sealed class WhoopClientTests
{
    private readonly FakeVault vault = new();
    private readonly FakeWhoop whoop = new();
    private readonly WhoopClient client;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public WhoopClientTests() => client = new WhoopClient(
        new HttpClient(whoop),
        new WhoopOptions
        {
            ClientId = "client",
            RedirectUri = "https://example.com/api/whoop/callback",
            KeyVaultUri = new Uri("https://example.vault.azure.net"),
            Scopes = WhoopOptions.DefaultScopes,
        },
        new WhoopSecretStore(vault),
        NullLogger<WhoopClient>.Instance);

    [Fact]
    public async Task A_run_cancelled_mid_exchange_still_stores_the_new_token()
    {
        using var run = new CancellationTokenSource();

        // The host starts shutting down after WHOOP has spent the old token
        // and before its answer is back.
        whoop.OnSpent = run.Cancel;

        await client.RefreshAsync(run.Token);

        Assert.Equal(whoop.LiveRefreshToken, vault.RefreshToken);
    }

    [Fact]
    public async Task A_run_cancelled_beforehand_spends_nothing()
    {
        using var run = new CancellationTokenSource();
        vault.OnRead = run.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RefreshAsync(run.Token));

        Assert.Equal(0, whoop.Exchanges);
        Assert.Equal(whoop.LiveRefreshToken, vault.RefreshToken);
    }

    [Fact]
    public async Task One_exchange_serves_every_call_in_a_run()
    {
        await client.GetProfileAsync(Token);
        await client.GetProfileAsync(Token);

        Assert.Equal(1, whoop.Exchanges);
    }

    [Fact]
    public async Task A_refused_access_token_is_renewed_and_the_call_made_again()
    {
        await client.GetProfileAsync(Token);
        whoop.RevokeAccess();

        var profile = await client.GetProfileAsync(Token);

        Assert.Equal(FakeWhoop.UserId, profile.UserId);
        Assert.Equal(2, whoop.Exchanges);
        Assert.Equal(whoop.LiveRefreshToken, vault.RefreshToken);
    }

    [Fact]
    public async Task A_dead_refresh_token_needs_consent()
    {
        vault.RefreshToken = "spent-long-ago";

        var refusal = await Assert.ThrowsAsync<WhoopAuthException>(() => client.RefreshAsync(Token));

        Assert.True(refusal.NeedsReauthorization);
    }

    /// <summary>
    /// The same status from the data API is about the request, and consenting
    /// again would change nothing.
    /// </summary>
    [Fact]
    public async Task A_cursor_WHOOP_no_longer_accepts_does_not()
    {
        var refusal = await Assert.ThrowsAsync<WhoopAuthException>(() => client.GetPageAsync(
            WhoopCollection.Workout, WhoopClient.MaxPageSize, start: null, nextToken: "stale", Token));

        Assert.Equal(HttpStatusCode.BadRequest, refusal.StatusCode);
        Assert.False(refusal.NeedsReauthorization);
    }

    /// <summary>The two secrets, in memory.</summary>
    private sealed class FakeVault : SecretClient
    {
        public string RefreshToken { get; set; } = "refresh-0";

        /// <summary>Runs after each read.</summary>
        public Action? OnRead { get; set; }

        public override Task<Response<KeyVaultSecret>> GetSecretAsync(
            string name,
            string? version = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var value = name == WhoopSecretStore.RefreshTokenName ? RefreshToken : "client-secret";

            if (name == WhoopSecretStore.RefreshTokenName)
            {
                OnRead?.Invoke();
            }

            return Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), null!));
        }

        public override Task<Response<KeyVaultSecret>> SetSecretAsync(
            string name,
            string value,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(WhoopSecretStore.RefreshTokenName, name);

            RefreshToken = value;

            return Task.FromResult(Response.FromValue(new KeyVaultSecret(name, value), null!));
        }
    }

    /// <summary>
    /// WHOOP, as far as the client can tell: one refresh token is live at a
    /// time and using it replaces it.
    /// </summary>
    private sealed class FakeWhoop : HttpMessageHandler
    {
        public const long UserId = 42;

        public int Exchanges { get; private set; }

        public string LiveRefreshToken => $"refresh-{Exchanges}";

        /// <summary>Runs once the old token is dead, before the answer leaves.</summary>
        public Action? OnSpent { get; set; }

        private string? liveAccessToken;

        public void RevokeAccess() => liveAccessToken = null;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var answer = request.Method == HttpMethod.Post
                ? Exchange(await request.Content!.ReadAsStringAsync(cancellationToken))
                : Read(request);

            // What a real connection does when its caller gives up waiting.
            cancellationToken.ThrowIfCancellationRequested();

            return answer;
        }

        private HttpResponseMessage Exchange(string form)
        {
            if (HttpUtility.ParseQueryString(form)["refresh_token"] != LiveRefreshToken)
            {
                return Answer(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
            }

            Exchanges++;
            liveAccessToken = $"access-{Exchanges}";
            OnSpent?.Invoke();

            return Answer(HttpStatusCode.OK, new
            {
                access_token = liveAccessToken,
                refresh_token = LiveRefreshToken,
                expires_in = 3600,
                scope = "offline read:profile",
            });
        }

        private HttpResponseMessage Read(HttpRequestMessage request)
        {
            if (request.Headers.Authorization?.Parameter != liveAccessToken)
            {
                return Answer(HttpStatusCode.Unauthorized, new { });
            }

            return request.RequestUri!.Query.Contains("nextToken=stale", StringComparison.Ordinal)
                ? Answer(HttpStatusCode.BadRequest, new { })
                : Answer(HttpStatusCode.OK, new { user_id = UserId });
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
