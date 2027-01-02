using ApiFunctionApp.Whoop;
using Xunit;

namespace IntegrationsFunctionApp.Tests;

/// <summary>
/// The gate on the one anonymous endpoint that can write to the vault: only a
/// state this app signed, within ten minutes of signing it.
/// </summary>
public sealed class WhoopOAuthStateTests
{
    private const string Key = "client-secret";

    private static readonly DateTimeOffset Issued = new(2026, 9, 3, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    [InlineData(-1, true)] // a clock slightly behind the one that issued it
    [InlineData(-2, false)]
    public void A_state_is_good_for_ten_minutes(int minutesLater, bool good) =>
        Assert.Equal(
            good,
            WhoopOAuthState.Validate(WhoopOAuthState.Create(Key, Issued), Key, Issued.AddMinutes(minutesLater)));

    [Fact]
    public void A_state_signed_with_another_key_is_refused() =>
        Assert.False(WhoopOAuthState.Validate(WhoopOAuthState.Create("another", Issued), Key, Issued));

    [Fact]
    public void A_state_given_a_later_time_is_refused()
    {
        var signature = WhoopOAuthState.Create(Key, Issued).Split('.')[1];
        var later = Issued.AddHours(1);

        Assert.False(WhoopOAuthState.Validate($"{later.ToUnixTimeSeconds()}.{signature}", Key, later));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1788436800")]
    [InlineData("1788436800.")]
    [InlineData(".c2lnbmF0dXJl")]
    [InlineData("soon.c2lnbmF0dXJl")]
    [InlineData("1788436800.not base64!")]
    public void Anything_else_is_refused_rather_than_thrown_on(string? state) =>
        Assert.False(WhoopOAuthState.Validate(state, Key, Issued));
}
