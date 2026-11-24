using System.Net.Http.Headers;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// Review M3: one window the server keeps failing on must not block the outbox, and a failing server must not be asked
/// every 10 s. The wiring is <c>SendLoopTests.APoisonWindow_DoesNotBlockTheOnesBehindIt</c>.
/// </summary>
public class SendRetryPolicyTests
{
    private static readonly DateTime Now = new(2026, 11, 24, 9, 0, 0, DateTimeKind.Utc);

    private static readonly WindowAnswer Stored = new(SendResult.Sent, 200);
    private static readonly WindowAnswer ServerError = new(SendResult.RetryLater, 500);
    private static readonly WindowAnswer NoAnswer = new(SendResult.RetryLater);

    private readonly SendRetryPolicy _policy = new();

    private static DateTime Minute(int n) => Now.AddMinutes(-60 + n);

    /// <summary>
    /// Runs one pass the way the send loop does: <paramref name="answer"/> says what each window gets. Returns the windows
    /// in the order they were tried.
    /// </summary>
    private List<DateTime> Pass(IReadOnlyList<DateTime> outbox, Func<DateTime, WindowAnswer> answer, DateTime? at = null)
    {
        var now = at ?? Now;
        var windows = outbox.Where(w => _policy.IsDue(w, now)).ToList();
        if (windows.Count == 0)
        {
            _policy.NothingToSend();
            return [];
        }

        var pass = _policy.BeginPass(windows, now);
        var tried = new List<DateTime>();
        while (pass.Next() is { } i)
        {
            tried.Add(windows[i]);
            pass.Answered(i, answer(windows[i]), now);
        }
        _policy.EndPass(pass);
        return tried;
    }

    // ---- offline: never steps over ----------------------------------------

    /// <summary>No answer means the network, not the window: the rest would fail the same way, each after its own timeout.</summary>
    [Fact]
    public void Offline_EndsThePassAtTheFirstWindow_AndNeverStepsOver()
    {
        DateTime[] outbox = [Minute(1), Minute(2), Minute(3)];

        for (var pass = 0; pass < 10; pass++)
            Assert.Equal([Minute(1)], Pass(outbox, _ => NoAnswer));

        Assert.False(_policy.IsHeldBack(Minute(1)));
        Assert.Empty(_policy.HeldBack());
    }

    /// <summary>A 403 is the account lacking the tracking permission — the same for every window, and the user's to fix.</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(425)]
    public void AnAnswerThatIsNotTheWindowsFault_EndsThePass_AndNeverStepsOver(int status)
    {
        DateTime[] outbox = [Minute(1), Minute(2)];

        for (var pass = 0; pass < 10; pass++)
            Assert.Equal([Minute(1)], Pass(outbox, w => w == Minute(1) ? new WindowAnswer(SendResult.RetryLater, status) : Stored));

        Assert.False(_policy.IsHeldBack(Minute(1)));
    }

    [Fact]
    public void SignedOut_EndsThePass_WithoutBackingOff()
    {
        Assert.Equal([Minute(1)], Pass([Minute(1), Minute(2)], _ => new WindowAnswer(SendResult.SignedOut)));

        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now));
    }

    // ---- one poison window among good ones --------------------------------

    /// <summary>
    /// The newest window is the probe: stored, the server works, and the pass walks on past the failing one. Every good
    /// window goes in the first pass.
    /// </summary>
    [Fact]
    public void APoisonWindow_DoesNotBlockTheOnesBehindIt()
    {
        DateTime[] outbox = [Minute(1), Minute(2), Minute(3), Minute(4)];

        var tried = Pass(outbox, w => w == Minute(1) ? ServerError : Stored);

        Assert.Equal([Minute(1), Minute(4), Minute(2), Minute(3)], tried);
        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now)); // windows got through: no backoff
    }

    /// <summary>
    /// After <see cref="SendRetryPolicy.HoldBackAfter"/> failures with others stored in between it is held back — skipped
    /// for a while, then tried again. Never dropped: a held-back window is still due once its wait is over.
    /// </summary>
    [Fact]
    public void APoisonWindow_IsHeldBack_AfterThreeFailuresWithOthersStored_ThenTriedLessOften()
    {
        var outbox = new List<DateTime> { Minute(1) };

        for (var n = 0; n < SendRetryPolicy.HoldBackAfter; n++)
        {
            Assert.False(_policy.IsHeldBack(Minute(1)));
            outbox.Add(Minute(10 + n)); // a new minute each pass, stored
            Pass(outbox, w => w == Minute(1) ? ServerError : Stored);
            outbox.RemoveAll(w => w != Minute(1));
        }

        Assert.True(_policy.IsHeldBack(Minute(1)));
        Assert.Equal([Minute(1)], _policy.HeldBack());

        // Skipped while it waits: the next minute goes without it.
        outbox.Add(Minute(20));
        Assert.Equal([Minute(20)], Pass(outbox, _ => Stored));
        outbox.Remove(Minute(20));

        var firstWait = SendRetryPolicy.FirstHeldBackWait;
        Assert.False(_policy.IsDue(Minute(1), Now + firstWait - TimeSpan.FromSeconds(1)));
        Assert.True(_policy.IsDue(Minute(1), Now + firstWait));

        // Failing again, with a window stored since: the wait doubles.
        outbox.Add(Minute(21));
        Pass(outbox, w => w == Minute(1) ? ServerError : Stored, Now + firstWait);
        Assert.False(_policy.IsDue(Minute(1), Now + firstWait + firstWait * 2 - TimeSpan.FromSeconds(1)));
        Assert.True(_policy.IsDue(Minute(1), Now + firstWait + firstWait * 2));
    }

    [Fact]
    public void AHeldBackWindowsWait_DoublesToAnHour()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), SendRetryPolicy.HeldBackWait(SendRetryPolicy.HoldBackAfter));
        Assert.Equal(TimeSpan.FromMinutes(4), SendRetryPolicy.HeldBackWait(SendRetryPolicy.HoldBackAfter + 1));
        Assert.Equal(TimeSpan.FromMinutes(32), SendRetryPolicy.HeldBackWait(SendRetryPolicy.HoldBackAfter + 4));
        Assert.Equal(TimeSpan.FromHours(1), SendRetryPolicy.HeldBackWait(SendRetryPolicy.HoldBackAfter + 5));
        Assert.Equal(TimeSpan.FromHours(1), SendRetryPolicy.HeldBackWait(100));
    }

    /// <summary>A window held back that the server takes after all leaves the list, and is stored like any other.</summary>
    [Fact]
    public void AHeldBackWindowTheServerTakes_IsNoLongerHeldBack()
    {
        var outbox = new List<DateTime> { Minute(1) };
        for (var n = 0; n < SendRetryPolicy.HoldBackAfter; n++)
        {
            outbox.Add(Minute(10 + n));
            Pass(outbox, w => w == Minute(1) ? ServerError : Stored);
            outbox.RemoveAll(w => w != Minute(1));
        }
        Assert.True(_policy.IsHeldBack(Minute(1)));

        Assert.Equal([Minute(1)], Pass(outbox, _ => Stored, Now + SendRetryPolicy.FirstHeldBackWait));

        Assert.False(_policy.IsHeldBack(Minute(1)));
        Assert.Empty(_policy.HeldBack());
    }

    /// <summary>
    /// A failure counts towards holding back only with another window stored since the last: a heartbeat route failing on
    /// everything is a broken server, and holding each window back in turn would hide it from the stall notice.
    /// </summary>
    [Fact]
    public void FailuresWithNothingStoredBetween_DoNotHoldAWindowBack()
    {
        for (var pass = 0; pass < 20; pass++)
            Pass([Minute(1)], _ => ServerError);

        Assert.False(_policy.IsHeldBack(Minute(1)));
    }

    /// <summary>A run of bad minutes: three failures in a row end the pass even after the probe got through.</summary>
    [Fact]
    public void ThreeFailuresInARow_EndThePass()
    {
        DateTime[] outbox = [Minute(1), Minute(2), Minute(3), Minute(4), Minute(5), Minute(6)];

        var tried = Pass(outbox, w => w == Minute(6) ? Stored : ServerError);

        Assert.Equal([Minute(1), Minute(6), Minute(2), Minute(3), Minute(4)], tried);
    }

    /// <summary>
    /// A run of bad minutes longer than a pass can walk is worked through over passes: each failing window is held back in
    /// turn, and the good ones behind the run still go.
    /// </summary>
    [Fact]
    public void ARunOfBadWindows_IsWorkedThrough_OverPasses()
    {
        var bad = Enumerable.Range(1, 8).Select(Minute).ToHashSet();
        var outbox = bad.Concat([Minute(30)]).ToList();
        var stored = new List<DateTime>();

        for (var pass = 0; pass < 40 && !stored.Contains(Minute(30)); pass++)
        {
            outbox.Add(Minute(31 + pass)); // a new good minute each pass
            Pass(outbox, w =>
            {
                if (bad.Contains(w)) return ServerError;
                stored.Add(w);
                return Stored;
            }, Now.AddMinutes(pass));
            outbox.RemoveAll(stored.Contains);
        }

        Assert.Contains(Minute(30), stored);
        Assert.All(bad, w => Assert.Contains(w, outbox)); // still pending: held back, never dropped
    }

    // ---- a server that fails everything -----------------------------------

    /// <summary>
    /// The probe fails too: the pass ends after two requests, nothing is held back however long it lasts, and the wait
    /// grows to <see cref="SendRetryPolicy.MaxBackoff"/>.
    /// </summary>
    [Fact]
    public void AServerFailingEverything_EndsThePassAfterTheProbe_AndBacksOff()
    {
        DateTime[] outbox = [Minute(1), Minute(2), Minute(3)];

        Assert.Equal([Minute(1), Minute(3)], Pass(outbox, _ => ServerError));
        Assert.Equal(TimeSpan.FromSeconds(20), _policy.NextWait(Now));

        Assert.Equal([Minute(1), Minute(3)], Pass(outbox, _ => ServerError));
        Assert.Equal(TimeSpan.FromSeconds(40), _policy.NextWait(Now));

        for (var pass = 0; pass < 20; pass++) Pass(outbox, _ => ServerError);

        Assert.Equal(SendRetryPolicy.MaxBackoff, _policy.NextWait(Now));
        Assert.Empty(_policy.HeldBack());
        Assert.True(_policy.IsBackingOff(Now));
    }

    [Fact]
    public void Offline_BacksOffTheSameWay()
    {
        for (var pass = 0; pass < 3; pass++) Pass([Minute(1)], _ => NoAnswer);

        Assert.Equal(TimeSpan.FromSeconds(80), _policy.NextWait(Now));
    }

    [Fact]
    public void TheRulesDownloadFailing_CountsAsAFailedPass()
    {
        _policy.CouldNotStart();
        _policy.CouldNotStart();

        Assert.Equal(TimeSpan.FromSeconds(40), _policy.NextWait(Now));
    }

    [Fact]
    public void TheBackoff_DoublesFromTenSecondsToFiveMinutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), SendRetryPolicy.Backoff(0));
        Assert.Equal(TimeSpan.FromSeconds(160), SendRetryPolicy.Backoff(4));
        Assert.Equal(TimeSpan.FromMinutes(5), SendRetryPolicy.Backoff(5));
        Assert.Equal(TimeSpan.FromMinutes(5), SendRetryPolicy.Backoff(1000));
    }

    // ---- 429 with Retry-After ---------------------------------------------

    /// <summary>The server said when: the outbox waits that long, and a wake (a capture, a sign-in) does not cut it short.</summary>
    [Fact]
    public void A429WithRetryAfter_HoldsTheOutbox_UntilItIsOver()
    {
        var throttled = new WindowAnswer(SendResult.RetryLater, 429, TimeSpan.FromSeconds(90));

        Assert.Equal([Minute(1)], Pass([Minute(1), Minute(2)], _ => throttled));

        Assert.Equal(TimeSpan.FromSeconds(90), _policy.NextWait(Now));
        _policy.Woken();
        Assert.False(_policy.MaySend(Now.AddSeconds(89)));
        Assert.True(_policy.IsBackingOff(Now.AddSeconds(89)));
        Assert.True(_policy.MaySend(Now.AddSeconds(90)));
        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now.AddSeconds(90)));
        Assert.False(_policy.IsHeldBack(Minute(1)));
    }

    /// <summary>A 503 that says when is the server speaking for every window: the pass ends there, no probe.</summary>
    [Fact]
    public void A503WithRetryAfter_EndsThePass_WithoutAProbe()
    {
        var unavailable = new WindowAnswer(SendResult.RetryLater, 503, TimeSpan.FromSeconds(30));

        Assert.Equal([Minute(1)], Pass([Minute(1), Minute(2), Minute(3)], _ => unavailable));
        Assert.False(_policy.MaySend(Now.AddSeconds(29)));
    }

    [Fact]
    public void A429WithoutRetryAfter_JustBacksOff()
    {
        Pass([Minute(1)], _ => new WindowAnswer(SendResult.RetryLater, 429));

        Assert.True(_policy.MaySend(Now));
        Assert.Equal(TimeSpan.FromSeconds(20), _policy.NextWait(Now));
    }

    [Fact]
    public void RetryAfter_IsReadAsADelayOrADate_NeverNegative_AtMostAnHour()
    {
        var now = new DateTimeOffset(Now);

        Assert.Equal(TimeSpan.FromSeconds(120), SendRetryPolicy.ReadRetryAfter(new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)), now));
        Assert.Equal(TimeSpan.FromMinutes(3), SendRetryPolicy.ReadRetryAfter(new RetryConditionHeaderValue(now.AddMinutes(3)), now));
        Assert.Equal(TimeSpan.Zero, SendRetryPolicy.ReadRetryAfter(new RetryConditionHeaderValue(now.AddMinutes(-3)), now));
        Assert.Equal(SendRetryPolicy.MaxRetryAfter, SendRetryPolicy.ReadRetryAfter(new RetryConditionHeaderValue(TimeSpan.FromDays(7)), now));
        Assert.Null(SendRetryPolicy.ReadRetryAfter(null, now));
    }

    // ---- recovery ---------------------------------------------------------

    /// <summary>The first window that gets through puts the loop back on 10 s, and so does a wake on purpose.</summary>
    [Fact]
    public void TheFirstSuccess_EndsTheBackoff()
    {
        for (var pass = 0; pass < 4; pass++) Pass([Minute(1)], _ => NoAnswer);
        Assert.True(_policy.IsBackingOff(Now));

        Assert.Equal([Minute(1), Minute(2)], Pass([Minute(1), Minute(2)], _ => Stored));

        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now));
        Assert.False(_policy.IsBackingOff(Now));
    }

    [Fact]
    public void AWakeOnPurpose_EndsTheBackoff()
    {
        for (var pass = 0; pass < 4; pass++) Pass([Minute(1)], _ => NoAnswer);

        _policy.Woken();

        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now));
    }

    /// <summary>A refusal is an answer about the content: the server works, so it is no reason to back off.</summary>
    [Fact]
    public void ARefusal_GetsThrough()
    {
        Pass([Minute(1)], _ => NoAnswer);

        Pass([Minute(1)], _ => new WindowAnswer(SendResult.Rejected, 400));

        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now));
    }

    [Fact]
    public void AnEmptyOutbox_IsNothingFailing()
    {
        Pass([Minute(1)], _ => NoAnswer);

        Pass([], _ => Stored);

        Assert.Equal(SendRetryPolicy.Interval, _policy.NextWait(Now));
    }

    /// <summary>The counts are for windows still pending; one not tried for two hours has gone, or waited out a sign-out.</summary>
    [Fact]
    public void AWindowNotTriedForTwoHours_IsForgotten()
    {
        var outbox = new List<DateTime> { Minute(1) };
        for (var n = 0; n < SendRetryPolicy.HoldBackAfter; n++)
        {
            outbox.Add(Minute(10 + n));
            Pass(outbox, w => w == Minute(1) ? ServerError : Stored);
            outbox.RemoveAll(w => w != Minute(1));
        }
        Assert.True(_policy.IsHeldBack(Minute(1)));

        Pass([Minute(50)], _ => Stored, Now + SendRetryPolicy.ForgetAfter + TimeSpan.FromSeconds(1));

        Assert.False(_policy.IsHeldBack(Minute(1)));
    }
}
