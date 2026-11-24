using System.Net.Http.Headers;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>What a send pass does after one window's answer.</summary>
internal enum SendStep
{
    /// <summary>Stored or refused: on to the next window.</summary>
    Next,

    /// <summary>The server failed on this window: the pass goes on without it, and it is tried again on a later pass.</summary>
    TryNextFirst,

    /// <summary>The pass ends here: the rest would wait the same way.</summary>
    Wait
}

/// <summary>One heartbeat's answer, as the policy reads it.</summary>
/// <param name="StatusCode">The server's answer; null when there was none (offline, a timeout, a token that wouldn't refresh).</param>
/// <param name="RetryAfter">The answer's <c>Retry-After</c>, already a duration; null without one.</param>
internal readonly record struct WindowAnswer(SendResult Result, int? StatusCode = null, TimeSpan? RetryAfter = null)
{
    public static WindowAnswer From(HeartbeatOutcome outcome) => new(outcome.Result, outcome.StatusCode, outcome.RetryAfter);
}

/// <summary>
/// When the send loop goes on past a window that keeps failing, and how long it waits between passes. Pure — no clock, no
/// network — like <see cref="RefreshPolicy"/>: the send loop passes the time in and does the sending. Send loop only.
/// </summary>
/// <remarks>
/// <para>
/// <b>One bad window must not block the outbox</b> (review M3). Windows go oldest first, and a pass used to stop at the
/// first one that had to wait — right when the server can't be reached, wrong when it fails on <i>that window's content</i>
/// every time: nothing behind it was ever sent, and after 30 days the retention deleted the lot.
/// </para>
/// <para>
/// So after a 5xx the pass tries one more window before it gives up: the <b>newest</b> of the pass, the minute least
/// likely to share whatever the oldest one has. Stored, the server works and the pass walks on, oldest first, past the
/// failing window; failing too, the server fails everything and the pass ends. <see cref="MaxFailuresInARow"/> failures
/// in a row end it as well, so a server that breaks mid-pass costs three requests, not fifty.
/// </para>
/// <para>
/// A window that failed <see cref="HoldBackAfter"/> times, <b>with another window stored between each failure</b>, is
/// held back: skipped until its wait is over (<see cref="HeldBackWait"/>, doubling to an hour), then tried again. It is
/// never dropped here — it still goes if the server takes it, and still falls under the 30-day retention. The counts
/// live in memory: a restart starts them again, which costs three failures. Only another <i>window</i> stored counts as
/// the server working: a heartbeat route that fails while the rules download works is a broken server, not a bad window,
/// and holding every window back in turn would hide it from the stall notice.
/// </para>
/// <para>
/// <b>Only a 5xx is a window's own failure.</b> No answer (offline, a timeout, DNS), a 401 the refresh couldn't cure, a
/// 403 (the account lacks the tracking permission — the user's to fix, and true of every window alike), 408, 409, 425 and
/// 429 end the pass: the rest would wait the same way.
/// </para>
/// <para>
/// <b>Backoff.</b> A pass that tried and got nothing through doubles the wait before the next one, from
/// <see cref="Interval"/> to <see cref="MaxBackoff"/>; a pass that stored or refused anything, or found nothing to send,
/// goes back to <see cref="Interval"/>, and so does <see cref="Woken"/> (the user signed in, paused, parked a thought). A
/// <c>Retry-After</c> (a 429, a 503) is honoured up to <see cref="MaxRetryAfter"/>, and a wake does not cut it short.
/// </para>
/// </remarks>
internal sealed class SendRetryPolicy
{
    internal const int HoldBackAfter = 3;
    internal const int MaxFailuresInARow = 3;
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);
    internal static readonly TimeSpan FirstHeldBackWait = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan MaxHeldBackWait = TimeSpan.FromHours(1);

    /// <summary>A window not tried for this long has left the outbox (sent, expired) or waited out a sign-out: forgotten.</summary>
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(2);

    private readonly Dictionary<DateTime, Failing> _failing = new();
    private long _stored;
    private int _failedPasses;
    private DateTime _notBeforeUtc = DateTime.MinValue;

    private sealed class Failing(long storedMark, DateTime lastFailedUtc)
    {
        /// <summary>Failures with another window stored before each one (the first counts as it is).</summary>
        public int Failures { get; set; } = 1;

        /// <summary>Windows stored so far, as of the last failure that counted.</summary>
        public long StoredMark { get; set; } = storedMark;

        public DateTime LastFailedUtc { get; set; } = lastFailedUtc;
    }

    /// <summary>False while a <c>Retry-After</c> is running: the outbox waits, whatever woke the loop.</summary>
    public bool MaySend(DateTime nowUtc) => nowUtc >= _notBeforeUtc;

    /// <summary>Whether the next pass is waiting longer than <see cref="Interval"/> — then a new minute does not wake it.</summary>
    public bool IsBackingOff(DateTime nowUtc) => _failedPasses > 0 || nowUtc < _notBeforeUtc;

    /// <summary>Whether a window failed often enough, with others stored meanwhile, to be held back.</summary>
    public bool IsHeldBack(DateTime windowStart) => _failing.TryGetValue(windowStart, out var f) && f.Failures >= HoldBackAfter;

    /// <summary>Whether a window may be tried in a pass at <paramref name="nowUtc"/>: any window not held back, or one whose wait is over.</summary>
    public bool IsDue(DateTime windowStart, DateTime nowUtc) =>
        !_failing.TryGetValue(windowStart, out var f) || f.Failures < HoldBackAfter || nowUtc >= f.LastFailedUtc + HeldBackWait(f.Failures);

    /// <summary>The windows held back now, for the status: they are left out of the stall measure, and shown as held back.</summary>
    public DateTime[] HeldBack() => [.. _failing.Where(f => f.Value.Failures >= HoldBackAfter).Select(f => f.Key).Order()];

    /// <summary>How long a window that failed <paramref name="failures"/> times waits before its next try.</summary>
    internal static TimeSpan HeldBackWait(int failures)
    {
        var doublings = Math.Clamp(failures - HoldBackAfter, 0, 16);
        var wait = FirstHeldBackWait * (1 << doublings);
        return wait < MaxHeldBackWait ? wait : MaxHeldBackWait;
    }

    /// <summary>The wait before the next pass after <paramref name="failedPasses"/> passes in a row got nothing through.</summary>
    internal static TimeSpan Backoff(int failedPasses)
    {
        var wait = Interval * (1 << Math.Clamp(failedPasses, 0, 16));
        return wait < MaxBackoff ? wait : MaxBackoff;
    }

    /// <summary>
    /// A <c>Retry-After</c> header as a duration from <paramref name="nowUtc"/>: a delay as it is, a date less now, never
    /// negative, at most <see cref="MaxRetryAfter"/> — a header saying "next week" is a server bug, not a reason to stop.
    /// </summary>
    public static TimeSpan? ReadRetryAfter(RetryConditionHeaderValue? header, DateTimeOffset nowUtc)
    {
        var wait = header?.Delta ?? (header?.Date is { } date ? date - nowUtc : null);
        if (wait is not { } w) return null;
        return w < TimeSpan.Zero ? TimeSpan.Zero : w < MaxRetryAfter ? w : MaxRetryAfter;
    }

    /// <summary>
    /// A pass over <paramref name="windows"/>, oldest first — the due ones only (<see cref="IsDue"/>). Windows not tried for
    /// <see cref="ForgetAfter"/> are forgotten on the way.
    /// </summary>
    public SendPass BeginPass(IReadOnlyList<DateTime> windows, DateTime nowUtc)
    {
        foreach (var gone in _failing.Where(f => nowUtc - f.Value.LastFailedUtc > ForgetAfter).Select(f => f.Key).ToList())
            _failing.Remove(gone);
        return new SendPass(this, windows);
    }

    /// <summary>The pass is over: back to <see cref="Interval"/> if it got anything through or had nothing to try, longer if not.</summary>
    public void EndPass(SendPass pass)
    {
        if (pass.GotThrough || pass.Attempts == 0 || pass.SignedOut) _failedPasses = 0;
        else _failedPasses++;
    }

    /// <summary>Nothing to send this pass (an empty outbox, or every window held back): nothing is failing.</summary>
    public void NothingToSend() => _failedPasses = 0;

    /// <summary>The pass couldn't start — the server rules are not known yet and their download failed. Counts as a failed pass.</summary>
    public void CouldNotStart() => _failedPasses++;

    /// <summary>Woken on purpose (<c>RequestSend</c>): the backoff starts again. A <c>Retry-After</c> still holds.</summary>
    public void Woken() => _failedPasses = 0;

    /// <summary>How long the loop waits after this pass: the backoff, or what a <c>Retry-After</c> still asks for, whichever is longer.</summary>
    public TimeSpan NextWait(DateTime nowUtc)
    {
        var backoff = Backoff(_failedPasses);
        var asked = _notBeforeUtc - nowUtc;
        return asked > backoff ? asked : backoff;
    }

    private void Stored(DateTime windowStart)
    {
        _stored++;
        _failing.Remove(windowStart);
    }

    private void Refused(DateTime windowStart) => _failing.Remove(windowStart);

    /// <summary>A failure counts once per window stored since the last one that counted: a server failing everything adds none.</summary>
    private void Failed(DateTime windowStart, DateTime nowUtc)
    {
        if (!_failing.TryGetValue(windowStart, out var f))
        {
            _failing[windowStart] = new Failing(_stored, nowUtc);
            return;
        }

        if (_stored > f.StoredMark)
        {
            f.Failures++;
            f.StoredMark = _stored;
        }
        f.LastFailedUtc = nowUtc;
    }

    private void Asked(TimeSpan? retryAfter, DateTime nowUtc)
    {
        if (retryAfter is { } wait && nowUtc + wait > _notBeforeUtc) _notBeforeUtc = nowUtc + wait;
    }

    /// <summary>
    /// One send pass: which window goes next, and what each answer means. Oldest first; after a 5xx with nothing stored
    /// yet, the newest window once (the probe).
    /// </summary>
    internal sealed class SendPass
    {
        private readonly SendRetryPolicy _policy;
        private readonly IReadOnlyList<DateTime> _windows;
        private readonly bool[] _tried;
        private int _cursor;
        private bool _probeWanted;
        private bool _probeUsed;
        private int _failuresInARow;
        private bool _stopped;

        internal SendPass(SendRetryPolicy policy, IReadOnlyList<DateTime> windows)
        {
            _policy = policy;
            _windows = windows;
            _tried = new bool[windows.Count];
        }

        /// <summary>Windows the server stored or refused this pass: it answered for their content, so it works.</summary>
        public bool GotThrough { get; private set; }

        public int Attempts { get; private set; }

        public bool SignedOut { get; private set; }

        private int StoredThisPass { get; set; }

        /// <summary>The index of the next window to send, or null when the pass is over.</summary>
        public int? Next()
        {
            if (_stopped) return null;

            if (_probeWanted && !_probeUsed)
            {
                _probeUsed = true;
                for (var i = _windows.Count - 1; i >= 0; i--)
                    if (!_tried[i]) return i;
                return null;
            }

            while (_cursor < _windows.Count && _tried[_cursor]) _cursor++;
            return _cursor < _windows.Count ? _cursor : null;
        }

        /// <summary>What the window at <paramref name="index"/> answered, and what the pass does next.</summary>
        public SendStep Answered(int index, WindowAnswer answer, DateTime nowUtc)
        {
            var start = _windows[index];
            _tried[index] = true;
            Attempts++;
            _policy.Asked(answer.RetryAfter, nowUtc);

            switch (answer.Result)
            {
                case SendResult.Sent:
                    _policy.Stored(start);
                    StoredThisPass++;
                    GotThrough = true;
                    _failuresInARow = 0;
                    return SendStep.Next;

                case SendResult.Rejected:
                    _policy.Refused(start);
                    GotThrough = true;
                    _failuresInARow = 0;
                    return SendStep.Next;

                case SendResult.SignedOut:
                    SignedOut = true;
                    return Stop();
            }

            if (answer.StatusCode is not (>= 500 and < 600)) return Stop();

            _policy.Failed(start, nowUtc);
            _failuresInARow++;

            if (answer.RetryAfter is not null) return Stop();               // the server said when; it applies to every window
            if (_failuresInARow >= MaxFailuresInARow) return Stop();         // broke mid-pass
            if (StoredThisPass == 0 && _probeUsed) return Stop();            // the probe failed too: the server fails everything
            if (StoredThisPass == 0) _probeWanted = true;
            return SendStep.TryNextFirst;
        }

        private SendStep Stop()
        {
            _stopped = true;
            return SendStep.Wait;
        }
    }
}
