using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>What broke the thread: a call, an absence, a break the user started from a nudge.</summary>
public enum ResumeTrigger
{
    Call,
    Away,
    Break
}

/// <summary>
/// A window as the nudges saw it in front: its handle, process and app name, and its title <b>after the local privacy
/// rules</b> — a window under a hide-title rule carries <see cref="TitleHidden"/>, and its title is never shown. The title is
/// the user's: it stays in memory, never in a log or on the wire.
/// </summary>
public sealed record ResumeWindow(nint Handle, string ProcessName, string AppName, string Title, bool TitleHidden)
{
    /// <summary>
    /// One stay per window <i>and</i> title: a browser keeps one window for all its tabs, so an hour of docs and YouTube in it
    /// is two stays, not one.
    /// </summary>
    internal (nint Handle, string Title) Key => (Handle, Title);

    /// <summary>The window as the nudges see it, or null when nothing worth returning to is in front.</summary>
    public static ResumeWindow? From(ActivitySample? sample, nint handle)
    {
        if (sample is null || handle == nint.Zero) return null;
        var app = string.IsNullOrWhiteSpace(sample.ProductName) ? sample.ProcessName : sample.ProductName.Trim();
        var hidden = string.IsNullOrWhiteSpace(sample.WindowTitle)
                     || sample.WindowTitle == PrivacyFilter.PrivateTitle(sample.ProcessName, sample.ProductName);
        return new ResumeWindow(handle, sample.ProcessName, app, sample.WindowTitle, hidden);
    }
}

/// <summary>What the toast points back at: the window, how long it was in front in the half hour before, and what broke it.</summary>
public sealed record ResumeDetails(ResumeTrigger Trigger, ResumeWindow Window, TimeSpan Stay);

public sealed record ResumeSettings(bool Enabled)
{
    public static ResumeSettings From(AppConfig config) => new(config.ResumeEnabled);
}

/// <summary>
/// "Before the call: thesis.docx — back to it?" (prompt 28, ideas B2). An interruption costs less in its minutes than in the
/// thread it breaks: after a call, a walk away or a break, the user often doesn't remember what they were in the middle of and
/// drifts into whatever is in front. The tracker saw it, so at the end of the interruption one toast names the window they
/// were working in, with a button that brings it back. Pure, like <see cref="AwayReturnPolicy"/>: the caller passes the time,
/// what each poll saw, and whether a window is still open.
/// </summary>
/// <remarks>
/// <para>
/// <b>The history</b> is in memory only: which window was in front, poll to poll, for the last few hours. Time is credited to
/// the window the previous poll found in front, only while someone was there and no gap went unseen. A restart starts it
/// empty, so nothing is offered about time before it.
/// </para>
/// <para>
/// <b>The interruptions</b> (decided 2026-12-01): a <b>call</b> — an app holding the microphone for at least
/// <see cref="MinCall"/>, from the first poll that found it held to the first that found it free; a locked screen says nothing
/// about the microphone, so it neither starts nor ends one. An <b>absence</b> the away question would ask about (15 min to 4 h,
/// told by the caller from <see cref="AwayReturnPolicy"/>, <see cref="AbsenceEnded"/>). A <b>break the user started</b> from a
/// nudge, from the first poll that found it open to the first that found it over.
/// </para>
/// <para>
/// <b>The window worth returning to</b> is the one with the most time in front in the <see cref="Lookback"/> before the
/// interruption began, at least <see cref="MinStay"/> in all (not unbroken: a glance at the chat doesn't reset it), not the
/// interrupting app itself (the apps that held the microphone during the call). The longest stay only: when it has closed, or
/// the user is already back in it, nothing is said.
/// </para>
/// <para>
/// <b>When.</b> At the interruption's end, to someone at the computer, held under the quiet conditions and let go
/// <see cref="HoldFor"/> after the end. A block starting wins: the start ramp sends the user somewhere new, so a resume due
/// then is dropped. A newer interruption replaces one still held. After an absence the away question asks, the window rides on
/// its toast (<see cref="TakeForAway"/>) instead of a toast of its own; if the server settles that question without a toast,
/// it comes back as its own (<see cref="Detach"/>).
/// </para>
/// </remarks>
public sealed class ResumePolicy
{
    internal static readonly TimeSpan Lookback = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MinStay = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MinCall = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(30);

    /// <summary>A press on the resume's own toast counts this long after it showed; the toast expires then.</summary>
    internal static readonly TimeSpan AnswerFor = TimeSpan.FromMinutes(30);

    /// <summary>History kept: the longest absence asked about (4 h) plus the look back before it.</summary>
    private static readonly TimeSpan KeepFor = AwayReturnPolicy.MaxAway + Lookback;

    private static readonly IReadOnlySet<string> NoApps = new HashSet<string>();

    private readonly List<Span> _spans = [];
    private DateTime? _lastPollUtc;
    private ResumeWindow? _inFront; // the window the last poll found in front, while someone was there
    private DateTime? _callStartUtc;
    private readonly HashSet<string> _callApps = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _breakStartUtc;
    private Pending? _pending;
    private Outstanding? _outstanding;
    private bool _withdrawn;
    private int _lastId;

    /// <summary>
    /// Folds in one poll. <paramref name="inFront"/> is the window in front while someone is there (null when away, locked or
    /// on an ignored window). <paramref name="microphoneInUse"/> is null when the poll can't say (locked).
    /// <paramref name="callApps"/> names the processes holding the microphone that this poll saw. <paramref name="inStartedBreak"/>:
    /// a break the user started from a nudge is open — read after the hyperfocus policy saw this poll, which ends it on the return.
    /// </summary>
    public void Record(DateTime nowUtc, ResumeWindow? inFront, bool? microphoneInUse, IReadOnlyCollection<string> callApps,
        bool inStartedBreak, TimeSpan maxObservedGap)
    {
        if (_lastPollUtc is { } last && _inFront is { } before && nowUtc > last && nowUtc - last <= maxObservedGap)
            Credit(before, last, nowUtc);
        _lastPollUtc = nowUtc;
        _inFront = inFront;
        Prune(nowUtc);

        if (microphoneInUse == true)
        {
            _callStartUtc ??= nowUtc;
            _callApps.UnionWith(callApps);
        }
        else if (microphoneInUse == false && _callStartUtc is { } callStart)
        {
            if (nowUtc - callStart >= MinCall) Interrupted(ResumeTrigger.Call, callStart, nowUtc, _callApps, waitForAway: false);
            _callStartUtc = null;
            _callApps.Clear();
        }

        if (inStartedBreak)
        {
            _breakStartUtc ??= nowUtc;
        }
        else if (_breakStartUtc is { } breakStart)
        {
            Interrupted(ResumeTrigger.Break, breakStart, nowUtc, NoApps, waitForAway: false);
            _breakStartUtc = null;
        }
    }

    /// <summary>
    /// An absence the away policy measured ended (15 min – 4 h, not a break the user started). <paramref name="askedAbout"/>: the
    /// away question will ask about it, so the window waits to ride on that toast.
    /// </summary>
    public void AbsenceEnded(DateTime fromUtc, DateTime toUtc, bool askedAbout) =>
        Interrupted(ResumeTrigger.Away, fromUtc, toUtc, NoApps, askedAbout);

    /// <summary>
    /// Tracking was paused: the history and any interruption being watched are forgotten, so nothing is measured across the
    /// pause. A resume already waiting stays — it is about time before the pause.
    /// </summary>
    public void Forget()
    {
        _spans.Clear();
        _lastPollUtc = null;
        _inFront = null;
        _callStartUtc = null;
        _callApps.Clear();
        _breakStartUtc = null;
    }

    /// <summary>A planned block is starting (the start ramp showed, or just did): it wins, and a resume waiting is dropped.</summary>
    public void BlockStarting() => _pending = null;

    /// <summary>
    /// The resume's own toast to show now, if any. <paramref name="isQuiet"/> is asked only when one is due;
    /// <paramref name="isOpen"/> only when it would show.
    /// </summary>
    public Nudge? TakeDue(DateTime nowUtc, ResumeSettings settings, bool isPresent, Func<bool> isQuiet, Func<ResumeWindow, bool> isOpen)
    {
        if (!settings.Enabled)
        {
            _pending = null;
            if (_outstanding is not null) Withdraw();
            return null;
        }

        if (_pending is not { } pending) return null;
        if (nowUtc - pending.EndedUtc > HoldFor || IsInFront(pending.Details.Window))
        {
            _pending = null;
            return null;
        }
        if (pending.WaitForAway) return null; // the away toast carries it (TakeForAway)
        if (!isPresent || isQuiet()) return null;

        _pending = null;
        if (!isOpen(pending.Details.Window)) return null;

        var nudge = new Nudge(++_lastId, NudgeKind.Resume, pending.Details.Stay, pending.Details.Window.AppName, Resume: pending.Details);
        _outstanding = new Outstanding(NudgeKind.Resume, nudge.Id, pending.Details, nowUtc + AnswerFor);
        _withdrawn = false;
        return nudge;
    }

    /// <summary>
    /// The window to put on the away question being shown (<paramref name="awayNudgeId"/>), if the absence it asks about has
    /// one. The away toast's answers stay as they were; its "Open …" button is this.
    /// </summary>
    public ResumeDetails? TakeForAway(int awayNudgeId, DateTime nowUtc, ResumeSettings settings, Func<ResumeWindow, bool> isOpen)
    {
        if (!settings.Enabled || _pending is not { WaitForAway: true } pending) return null;
        _pending = null;
        if (nowUtc - pending.EndedUtc > HoldFor || IsInFront(pending.Details.Window) || !isOpen(pending.Details.Window)) return null;

        _outstanding = new Outstanding(NudgeKind.AwayReturn, awayNudgeId, pending.Details, nowUtc + AwayReturnPolicy.AnswerFor);
        _withdrawn = false;
        return pending.Details;
    }

    /// <summary>
    /// The away question <paramref name="awayNudgeId"/> was settled without a toast (the server already held the absence): the
    /// window it carried gets a toast of its own. Null when it carried none, or a newer one replaced it.
    /// </summary>
    public Nudge? Detach(int awayNudgeId, DateTime nowUtc)
    {
        if (_outstanding is not { Kind: NudgeKind.AwayReturn } outstanding || outstanding.NudgeId != awayNudgeId) return null;

        var nudge = new Nudge(++_lastId, NudgeKind.Resume, outstanding.Details.Stay, outstanding.Details.Window.AppName,
            Resume: outstanding.Details);
        _outstanding = new Outstanding(NudgeKind.Resume, nudge.Id, outstanding.Details, nowUtc + AnswerFor);
        return nudge;
    }

    /// <summary>
    /// A press on a toast carrying a resume — its own, or the away question's "Open …". The window to bring back for
    /// <see cref="NudgeResponse.BackToIt"/>; null for any other answer, and when the toast is no longer current (answered,
    /// replaced, too old). Any press on the toast settles it.
    /// </summary>
    public ResumeWindow? Respond(NudgeKind kind, int nudgeId, NudgeResponse response, DateTime nowUtc)
    {
        if (_outstanding is not { } outstanding || outstanding.Kind != kind || outstanding.NudgeId != nudgeId) return null;
        _outstanding = null;
        return response == NudgeResponse.BackToIt && nowUtc <= outstanding.AnswerUntilUtc ? outstanding.Details.Window : null;
    }

    /// <summary>True once when the resume's own toast should leave the notification centre (the switch went off).</summary>
    public bool TakeWithdrawn()
    {
        var withdrawn = _withdrawn;
        _withdrawn = false;
        return withdrawn;
    }

    /// <summary>Shows the toast now, so its text and buttons can be tried by hand. Its window is no window: Back to it does nothing.</summary>
    internal Nudge IssueForTest(DateTime nowUtc)
    {
        var details = new ResumeDetails(ResumeTrigger.Call,
            new ResumeWindow(nint.Zero, "notepad", "Notepad", "Test window", TitleHidden: false), TimeSpan.FromMinutes(25));
        var nudge = new Nudge(++_lastId, NudgeKind.Resume, details.Stay, details.Window.AppName, Resume: details);
        _outstanding = new Outstanding(NudgeKind.Resume, nudge.Id, details, nowUtc + AnswerFor);
        return nudge;
    }

    /// <summary>
    /// The window with the most time in front in the look back before <paramref name="startUtc"/>, if it has enough, then the
    /// resume waiting for the user's return. Nothing worth returning to clears a resume still held: it is older.
    /// </summary>
    private void Interrupted(ResumeTrigger trigger, DateTime startUtc, DateTime endedUtc, IReadOnlySet<string> interrupting, bool waitForAway)
    {
        var from = startUtc - Lookback;
        var best = _spans
            .Where(s => s.ToUtc > from && s.FromUtc < startUtc && !interrupting.Contains(s.Window.ProcessName))
            .GroupBy(s => s.Window.Key)
            .Select(g => (Window: g.Last().Window, Stay: g.Aggregate(TimeSpan.Zero, (sum, s) => sum + Overlap(s, from, startUtc)), Last: g.Max(s => s.ToUtc)))
            .Where(x => x.Stay >= MinStay)
            .OrderByDescending(x => x.Stay)
            .ThenByDescending(x => x.Last)
            .FirstOrDefault();

        _pending = best.Window is null
            ? null
            : new Pending(new ResumeDetails(trigger, best.Window, best.Stay), endedUtc, waitForAway);
    }

    private bool IsInFront(ResumeWindow window) => _inFront?.Key == window.Key;

    private void Credit(ResumeWindow window, DateTime fromUtc, DateTime toUtc)
    {
        if (_spans.Count > 0 && _spans[^1] is var lastSpan && lastSpan.Window.Key == window.Key && lastSpan.ToUtc == fromUtc)
        {
            _spans[^1] = lastSpan with { ToUtc = toUtc, Window = window };
            return;
        }
        _spans.Add(new Span(window, fromUtc, toUtc));
    }

    private void Prune(DateTime nowUtc)
    {
        var keepFrom = nowUtc - KeepFor;
        var old = 0;
        while (old < _spans.Count && _spans[old].ToUtc < keepFrom) old++;
        if (old > 0) _spans.RemoveRange(0, old);
    }

    private static TimeSpan Overlap(Span span, DateTime fromUtc, DateTime toUtc)
    {
        var overlap = (span.ToUtc < toUtc ? span.ToUtc : toUtc) - (span.FromUtc > fromUtc ? span.FromUtc : fromUtc);
        return overlap > TimeSpan.Zero ? overlap : TimeSpan.Zero;
    }

    private void Withdraw()
    {
        if (_outstanding?.Kind == NudgeKind.Resume) _withdrawn = true;
        _outstanding = null;
    }

    private sealed record Span(ResumeWindow Window, DateTime FromUtc, DateTime ToUtc);

    private sealed record Pending(ResumeDetails Details, DateTime EndedUtc, bool WaitForAway);

    private sealed record Outstanding(NudgeKind Kind, int NudgeId, ResumeDetails Details, DateTime AnswerUntilUtc);
}
