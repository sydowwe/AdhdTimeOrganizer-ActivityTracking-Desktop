using System.Net;
using System.Text;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// Every access-token expiry used to cost a failed request first — the installed tracker logged 80 "Got 401 … refreshing"
/// in three days. The token is now refreshed a minute before its lifetime runs out (review L15, prompt 20).
/// </summary>
public sealed class EarlyRefreshTests : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"early-refresh-{Guid.NewGuid():N}");
    private readonly WallClock _clock = new();
    private readonly TokenServer _server;
    private readonly AppConfig _config;
    private readonly ApiClient _api;

    public EarlyRefreshTests()
    {
        _server = new TokenServer(_clock);
        _config = new AppConfig
        {
            FilePath = Path.Combine(_dir, "config.json"),
            ApiBaseUrl = "https://server.test",
            RefreshToken = "refresh-0"
        };
        _api = new ApiClient(_config, _server, _clock);
    }

    // ---- the pure part ----------------------------------------------------

    [Fact]
    public void TheLifetime_IsExpLessIat()
    {
        Assert.Equal(Lifetime, RefreshPolicy.LifetimeOf(Jwt(iat: 1_800_000_000, exp: 1_800_000_000 + 900)));
    }

    /// <summary>Not the expiry itself: this PC's clock may be off the server's, and one running ahead would refresh on every request.</summary>
    [Fact]
    public void TheDueTime_IsMeasuredFromArrival_OnThisPcsClock()
    {
        var arrived = new DateTimeOffset(2020, 1, 1, 9, 0, 0, TimeSpan.Zero); // years off the token's own iat

        Assert.Equal(arrived + Lifetime - RefreshPolicy.RefreshAhead,
            RefreshPolicy.RefreshDueAt(arrived, RefreshPolicy.LifetimeOf(Jwt(iat: 1_800_000_000, exp: 1_800_000_900))));
    }

    [Theory]
    [InlineData("access")]
    [InlineData("a.b.c")]
    [InlineData("a.e30.c")] // {} — no claims
    [InlineData("")]
    public void AnUnreadableToken_HasNoLifetime(string token)
    {
        Assert.Null(RefreshPolicy.LifetimeOf(token));
    }

    [Fact]
    public void ATokenWithoutIat_OrRunningBackwards_HasNoLifetime()
    {
        Assert.Null(RefreshPolicy.LifetimeOf(Jwt(iat: null, exp: 1_800_000_900)));
        Assert.Null(RefreshPolicy.LifetimeOf(Jwt(iat: 1_800_000_900, exp: 1_800_000_000)));
    }

    /// <summary>Refreshing a minute ahead of a two-minute token would refresh on nearly every request: then a 401 does it.</summary>
    [Fact]
    public void ATooShortLifetime_IsRefreshedOnA401Only()
    {
        Assert.Null(RefreshPolicy.RefreshDueAt(DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(2)));
        Assert.Null(RefreshPolicy.RefreshDueAt(DateTimeOffset.UnixEpoch, null));
    }

    // ---- against a server -------------------------------------------------

    /// <summary>A heartbeat inside the token's life uses it; one within the last minute refreshes first and never meets a 401.</summary>
    [Fact]
    public async Task AToken_IsRefreshedAMinuteBeforeItRunsOut_WithoutA401()
    {
        Assert.True(await _api.TryRestoreSessionAsync());

        _clock.Advance(Lifetime - RefreshPolicy.RefreshAhead - TimeSpan.FromSeconds(1));
        Assert.Equal(SendResult.Sent, (await Send()).Result);
        Assert.Equal(1, _server.Refreshes);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SendResult.Sent, (await Send()).Result);

        Assert.Equal(2, _server.Refreshes);
        Assert.Equal(0, _server.Unauthorized);
        Assert.Equal("refresh-2", _config.RefreshToken);
    }

    /// <summary>After a sleep past the token's life, the first request refreshes first instead of collecting a 401.</summary>
    [Fact]
    public async Task ATokenThatRanOutDuringASleep_IsRefreshedBeforeTheFirstRequest()
    {
        Assert.True(await _api.TryRestoreSessionAsync());

        _clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(SendResult.Sent, (await Send()).Result);

        Assert.Equal(2, _server.Refreshes);
        Assert.Equal(0, _server.Unauthorized);
    }

    /// <summary>A refresh ahead of time that fails keeps the session and sends with the token held, which is still good.</summary>
    [Fact]
    public async Task ARefreshAheadThatFails_SendsWithTheTokenHeld()
    {
        Assert.True(await _api.TryRestoreSessionAsync());
        _clock.Advance(Lifetime - TimeSpan.FromSeconds(30));
        _server.RefreshFails = true;

        Assert.Equal(SendResult.Sent, (await Send()).Result);

        Assert.Equal(2, _server.Refreshes);
        Assert.True(_api.HasSession);
    }

    /// <summary>A token we can't read is refreshed as before: on the server's 401.</summary>
    [Fact]
    public async Task AnUnreadableToken_IsRefreshedOnA401_AsBefore()
    {
        _server.IssueJwts = false;
        Assert.True(await _api.TryRestoreSessionAsync());

        _clock.Advance(Lifetime + TimeSpan.FromMinutes(1));
        Assert.Equal(SendResult.Sent, (await Send()).Result);

        Assert.Equal(2, _server.Refreshes);
        Assert.Equal(1, _server.Unauthorized);
    }

    private Task<HeartbeatOutcome> Send() =>
        _api.SendActivityWindowAsync(new ActivityWindow { WindowStart = DateTime.UtcNow, Entries = [] }, TestContext.Current.CancellationToken);

    public void Dispose()
    {
        _api.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A token shaped like the server's: header, payload with the two claims read, a signature nobody checks.</summary>
    private static string Jwt(long? iat, long exp)
    {
        static string Part(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var claims = iat is { } issued
            ? $$"""{"sub":"1","email":"someone@example.test","iat":{{issued}},"exp":{{exp}}}"""
            : $$"""{"sub":"1","exp":{{exp}}}""";
        return $"{Part("""{"alg":"ES256","typ":"JWT"}""")}.{Part(claims)}.c2lnbmF0dXJl";
    }

    /// <summary>
    /// Issues a fresh pair on each refresh — a JWT living <see cref="Lifetime"/> by the server's clock, which is the test's — and
    /// answers a heartbeat 401 when its token has run out.
    /// </summary>
    private sealed class TokenServer(WallClock clock) : HttpMessageHandler
    {
        private readonly Dictionary<string, DateTimeOffset> _expires = new();

        public bool IssueJwts { get; set; } = true;
        public bool RefreshFails { get; set; }
        public int Refreshes { get; private set; }
        public int Unauthorized { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/auth/tracker/refresh":
                    Refreshes++;
                    if (RefreshFails) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                    var issued = now.ToUnixTimeSeconds();
                    var access = IssueJwts ? Jwt(issued, issued + (long)Lifetime.TotalSeconds) : $"opaque-{Refreshes}";
                    _expires[access] = now + Lifetime;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{ "accessToken": "{{access}}", "refreshToken": "refresh-{{Refreshes}}" }""",
                            Encoding.UTF8, "application/json")
                    });

                case "/api/tracker/desktop/heartbeat":
                    var token = request.Headers.Authorization?.Parameter ?? "";
                    if (!_expires.TryGetValue(token, out var expires) || now >= expires)
                    {
                        Unauthorized++;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("1") });

                default:
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }

    /// <summary>Wall time and the monotonic timestamp, both moved only when told.</summary>
    private sealed class WallClock : TimeProvider
    {
        private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => Start + _elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsed.Ticks;
        public void Advance(TimeSpan by) => _elapsed += by;
    }
}
