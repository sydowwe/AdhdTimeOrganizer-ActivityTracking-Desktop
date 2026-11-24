using System.Net;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>How one refresh ended, as far as the tracker can tell.</summary>
internal abstract record RefreshAttempt
{
    /// <summary>The server answered. <paramref name="HasTokens"/>: the answer carried both tokens.</summary>
    public sealed record Answered(HttpStatusCode Status, bool HasTokens = false) : RefreshAttempt;

    /// <summary>Failed before the request was written: no DNS answer, no connection, no TLS. Nothing was rotated.</summary>
    public sealed record NotSent : RefreshAttempt;

    /// <summary>
    /// Failed after the request was written: a timeout, a dropped connection, an unreadable answer, an exit that
    /// would not wait. The server may have rotated the token and the answer is gone.
    /// </summary>
    public sealed record Lost : RefreshAttempt;

    /// <summary>What a failed send says about whether the request ever left the machine.</summary>
    public static RefreshAttempt FromFailure(Exception ex) =>
        ex is HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
        }
            ? new NotSent()
            : new Lost();
}

internal enum RefreshDecision
{
    /// <summary>Store the new pair.</summary>
    Save,
    /// <summary>The server refused the token: the session is over.</summary>
    SignOut,
    /// <summary>The saved token is still ours to use; this refresh fails and a later one tries again.</summary>
    KeepTokens
}

/// <summary>
/// What a refresh outcome means for the session, and when the same token may be sent again. Pure, like
/// <see cref="DriftPolicy"/> — <see cref="ApiClient"/> does the sending and the clock.
/// </summary>
/// <remarks>
/// <para>Only the server refusing the token (400/401/403) ends the session. Offline, a throttle or a 5xx keeps it.</para>
/// <para>The access token is refreshed <see cref="RefreshAhead"/> before it runs out (<see cref="RefreshDueAt"/>), inside the
/// same gate and under the same rules; an unreadable token is refreshed on a 401.</para>
/// <para>The server rotates the refresh token on every call. For a token client it exchanges a replay of the rotated
/// token whose successor nobody used again — a lost answer, not theft — but only once the rotation is more than 5 s
/// old. Inside those 5 s it answers 409 ("rotated moments ago, try again shortly"); a server from before 409 answers
/// 401 there, which would end the session. So a token that may have been rotated without us seeing the answer is held
/// back for <see cref="ReplayDelay"/>, whichever caller sends it next.</para>
/// </remarks>
internal static class RefreshPolicy
{
    /// <summary>Past the server's 5 s grace, with a second to spare for a request that arrives late.</summary>
    internal static readonly TimeSpan ReplayDelay = TimeSpan.FromSeconds(6);

    public static RefreshDecision Decide(RefreshAttempt attempt) => attempt switch
    {
        RefreshAttempt.Answered { Status: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices, HasTokens: true } => RefreshDecision.Save,
        RefreshAttempt.Answered { Status: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => RefreshDecision.SignOut,
        _ => RefreshDecision.KeepTokens
    };

    /// <summary>
    /// Whether the attempt may have rotated the token without us seeing the new one: sent and then lost, a 2xx
    /// without both tokens, a 409, or a 5xx (rotation commits before the access token is minted).
    /// </summary>
    public static bool LeftTheTokenUncertain(RefreshAttempt attempt) => attempt switch
    {
        RefreshAttempt.Lost => true,
        RefreshAttempt.NotSent => false,
        RefreshAttempt.Answered { Status: HttpStatusCode.Conflict } => true,
        RefreshAttempt.Answered { Status: >= HttpStatusCode.InternalServerError } => true,
        RefreshAttempt.Answered answered => (int)answered.Status is >= 200 and < 300 && !answered.HasTokens,
        _ => false
    };

    /// <summary>How long to hold a send back, given how long ago an attempt left the token uncertain (null: never).</summary>
    public static TimeSpan WaitBeforeSending(TimeSpan? sinceUncertain) =>
        sinceUncertain is { } since && since < ReplayDelay ? ReplayDelay - since : TimeSpan.Zero;

    /// <summary>How long before the access token runs out it is refreshed: every expiry used to cost a 401 first.</summary>
    internal static readonly TimeSpan RefreshAhead = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The access token's lifetime, <c>exp</c> less <c>iat</c>, read from its payload without checking the signature — it is
    /// our own server's token, and a wrong figure only moves a refresh. Null when it can't be read: then the token is
    /// refreshed on a 401, as before. Nothing else in the payload is read (it holds the account's email).
    /// </summary>
    /// <remarks>
    /// The lifetime, not <c>exp</c> itself: this PC's clock may be minutes off the server's, and a clock running ahead would
    /// refresh on every request. The lifetime is measured from when the token arrived, on this PC's clock
    /// (<see cref="RefreshDueAt"/>).
    /// </remarks>
    public static TimeSpan? LifetimeOf(string? accessToken)
    {
        var parts = accessToken?.Split('.');
        if (parts is not { Length: 3 }) return null;

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var json = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(payload));
            if (json.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !json.RootElement.TryGetProperty("iat", out var iat) || !iat.TryGetInt64(out var issued)
                || !json.RootElement.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out var expires))
                return null;

            var lifetime = TimeSpan.FromSeconds(expires - issued);
            return lifetime > TimeSpan.Zero ? lifetime : null;
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// When a token that arrived at <paramref name="receivedUtc"/> is due for a refresh: <see cref="RefreshAhead"/> before its
    /// lifetime runs out. Null — refresh on a 401 only — when the lifetime is unknown, or too short to refresh ahead of
    /// (twice <see cref="RefreshAhead"/>): every request would refresh.
    /// </summary>
    public static DateTimeOffset? RefreshDueAt(DateTimeOffset receivedUtc, TimeSpan? lifetime) =>
        lifetime is { } l && l > RefreshAhead * 2 ? receivedUtc + l - RefreshAhead : null;
}
