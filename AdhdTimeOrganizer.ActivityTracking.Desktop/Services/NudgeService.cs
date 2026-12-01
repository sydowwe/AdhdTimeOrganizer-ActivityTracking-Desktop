using System.Diagnostics;
using System.Text.Json;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Native;
using Serilog;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>
/// Hyperfocus, break, drift and start-ramp nudges: feeds each poll to <see cref="HyperfocusPolicy"/>, each sent minute's
/// server verdict to <see cref="DriftPolicy"/> and its plan to <see cref="StartRampPolicy"/>, and shows what they ask for.
/// The drift nudge and the ramp only read what the heartbeat answered; the two things that reach the server are the
/// ramp's Start now, which starts the block in the planner, and its Not this one, which cancels it there.
/// </summary>
/// <remarks>
/// <para>
/// Fed by the tracker's poll loop, so pausing tracking pauses nudges too: a paused tracker isn't watching,
/// and the policy counts the paused time as a break if it was long enough. The break timer has its own
/// timer, so the "break's over" nudge comes even while paused. Drift is fed from the send loop, a minute
/// at a time, and a paused tracker sends no new minutes.
/// </para>
/// <para>
/// A call with no keyboard input is not a break: while an app holds the microphone the user counts as
/// present here. That is for nudges only — what the tracker records and sends doesn't change.
/// </para>
/// <para>
/// Threads: polls arrive on the poll loop's thread, minutes on the send loop's, the break timer on the thread
/// pool, button presses on the thread pool and are posted to the UI thread (they can change and save the config,
/// which the Settings form edits there). Everything that touches a policy holds <see cref="_lock"/>. No WinForms
/// objects here.
/// </para>
/// </remarks>
public sealed class NudgeService : IDisposable
{
    private static readonly TimeSpan MicrophoneCheckEvery = TimeSpan.FromSeconds(10);

    /// <summary>The start ramp speaks only to someone at the computer: a poll found them present this recently.</summary>
    private static readonly TimeSpan RampPresentFor = TimeSpan.FromMinutes(1);

    /// <summary>"Switch plan" opens today's planner.</summary>
    internal const string PlannerPath = "/day-planner";

    /// <summary>
    /// "Start now" opens the web app's home with the block's timer already running (its <c>useTrackLink</c>). A web app
    /// from before the link just opens home.
    /// </summary>
    internal static string TrackPath(long plannerTaskId) => $"/?track={plannerTaskId}";

    /// <summary>
    /// "Review" opens the web app's evening review page: one card per app the day left unmapped, busiest first, each
    /// answered Map / Ignore / Skip. <c>date</c> names the day — yesterday's date for an evening past midnight; without
    /// it the page reviews today. The rule grid stays one click away on the page ("Edit rules").
    /// </summary>
    internal static string UnmappedReviewPath(DateOnly? date) =>
        "/activity-tracking/desktop/review"
        + (date is { } d ? $"?date={d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}" : "");

    /// <summary>
    /// The away question's "Something else" opens the web app's manual log with the absence filled in: <c>start</c> and
    /// <c>end</c> as UTC instants with their <c>Z</c>, which the page shows on the user's clock. A web app from before the
    /// parameters opens the empty form.
    /// </summary>
    internal static string ManualLogPath(DateTime fromUtc, DateTime toUtc) =>
        $"/activity-history/manual?start={Instant(fromUtc)}&end={Instant(toUtc)}";

    private static string Instant(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The invite on screen, for the day its Review opens; set on the send loop, read on the toast's thread.</summary>
    private volatile UnmappedInvite? _review;

    public static string DefaultDriftStatePath { get; } = Path.Combine(AppConfig.ConfigDirectory, "drift.json");

    private const string StartRampStateFileName = "start-ramp.json";

    private const string BlockEndStateFileName = "block-end.json";

    private const string ChimeStateFileName = "time-chime.json";

    private readonly AppConfig _config;
    private readonly SynchronizationContext? _uiContext;
    private readonly INudgeNotifier _notifier;
    private readonly Action<Uri> _openInBrowser;
    private readonly Action? _signIn;
    private readonly Action<string> _openFolder;
    private readonly Func<long, Task<bool>> _startBlock;
    private readonly Func<long, Task<bool>> _skipBlock;
    private readonly Action? _capture;
    private readonly Action<PlannedBlock>? _noteStop;
    private readonly Action<BreakReport>? _reportBreak;
    private readonly Action<AwayAnswered>? _reportAway;
    private readonly Func<DateTime, DateTime, CancellationToken, Task<AwayKnown?>>? _readAway;
    private readonly string _driftStatePath;

    /// <summary>How long the away toast waits for the server's account of the absence before asking without it.</summary>
    internal static readonly TimeSpan AwayReadTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The latest away toast's read-then-show, so tests can wait for it. Completed when there is none.</summary>
    internal Task AwayShown { get; private set; } = Task.CompletedTask;
    private readonly string _rampStatePath;
    private readonly string _blockEndStatePath;
    private readonly string _chimeStatePath;
    private readonly ILogger _log = Log.ForContext<NudgeService>();

    private readonly Lock _lock = new();
    private readonly OrderedStateFiles _stateFiles = new();

    /// <summary>Numbers each evaluation's snapshots, so they reach the disk in the order they were taken. Under <see cref="_lock"/>.</summary>
    private long _snapshotNumber;
    private readonly HyperfocusPolicy _policy = new(TimeSpan.FromSeconds(10));
    private readonly DriftPolicy _drift = new();
    private readonly StartRampPolicy _ramp = new();
    private readonly BlockEndPolicy _blockEnd = new();
    private readonly AwayReturnPolicy _away = new();
    private readonly ResumePolicy _backToIt = new();
    private readonly Func<bool> _microphoneInUse;
    private readonly Func<ResumeWindow, bool> _isWindowOpen;
    private readonly Func<nint, bool> _bringBack;
    private readonly ChimeSchedule _chime;
    private readonly UploadHealthPolicy _upload = new();
    private readonly RecordingHealthPolicy _recording = new();
    private readonly PauseReminderPolicy _pause = new();
    private readonly Action? _resume;
    private readonly System.Threading.Timer _breakTimer;

    private DateTime _microphoneCheckedUtc = DateTime.MinValue;
    private bool _isMicrophoneInUse;
    private string? _quietReason;
    private DateTime _presentUtc = DateTime.MinValue; // the last poll that found someone at the computer (under _lock)

    // When each family last showed a toast, for the gap between them (under _lock).
    private DateTime? _hyperfocusShownUtc;
    private DateTime? _driftShownUtc;
    private DateTime? _rampShownUtc;
    private bool _driftChanged;
    private bool _rampChanged;
    private bool _blockEndChanged;
    private bool _chimeChanged;

    /// <param name="uiContext">Where button presses are handled; the tray's.</param>
    /// <param name="signIn">"Sign in" on an upload notice; opens the sign-in form on the UI thread. Null does nothing.</param>
    /// <param name="startBlock">The start ramp's "Start now" on the server; null starts nothing there.</param>
    /// <param name="skipBlock">The start ramp's "Not this one" on the server; null skips nothing there.</param>
    /// <param name="capture">A drift toast's "Capture a thought": opens the capture box on the UI thread. Null does nothing.</param>
    /// <param name="reportBreak">A started break changed (prompt 10): hands it to <see cref="BreakReporter"/>. Null tells no one.</param>
    /// <param name="resume">"Resume" on a pause reminder; resumes tracking on the UI thread. Null does nothing.</param>
    /// <param name="reportAway">An absence answered with an activity (prompt 23): hands it to <see cref="AwayReporter"/>. Null tells no one.</param>
    /// <param name="readAway">
    /// What the server already knows about an absence (<c>ApiClient.FetchAwayKnownAsync</c>), null when it couldn't say. Null
    /// shows the away toast without asking.
    /// </param>
    /// <param name="noteStop">
    /// A block-end heads-up's "Note where I stopped" (prompt 27): opens the capture box in "stopped at" mode for that block, on the
    /// UI thread. Null does nothing.
    /// </param>
    public NudgeService(AppConfig config, SynchronizationContext? uiContext, Action? signIn = null,
        Func<long, Task<bool>>? startBlock = null, Func<long, Task<bool>>? skipBlock = null, Action? capture = null,
        Action<BreakReport>? reportBreak = null, Action? resume = null, Action<AwayAnswered>? reportAway = null,
        Func<DateTime, DateTime, CancellationToken, Task<AwayKnown?>>? readAway = null, Action<PlannedBlock>? noteStop = null)
        : this(config, uiContext, onActivated => new NudgeNotifier(onActivated), OpenInBrowser, DefaultDriftStatePath, signIn,
            startBlock: startBlock, skipBlock: skipBlock, capture: capture, reportBreak: reportBreak, resume: resume,
            reportAway: reportAway, readAway: readAway, noteStop: noteStop, microphoneInUse: MicrophoneUsage.IsInUse,
            isWindowOpen: IsWindowOpen, bringBack: Win32.BringBack)
    {
    }

    /// <summary>
    /// The window is still there and still the same app's: a handle Windows has reused for another window is not it.
    /// </summary>
    private static bool IsWindowOpen(ResumeWindow window) =>
        window.Handle != nint.Zero && Win32.IsWindow(window.Handle)
        && string.Equals(ProcessInfoCache.GetForWindow(window.Handle, out _)?.ProcessName, window.ProcessName, StringComparison.OrdinalIgnoreCase);

    /// <param name="createNotifier">Given the button-press handler; tests pass a fake, so nothing registers with Windows.</param>
    /// <param name="openInBrowser">"Switch plan", "Start now"; tests record it instead.</param>
    /// <param name="driftStatePath">
    /// Where <see cref="DriftState"/> is kept across restarts; <see cref="StartRampState"/> is kept beside it.
    /// </param>
    /// <param name="signIn">"Sign in"; tests count it.</param>
    /// <param name="openFolder">"Open log folder"; tests record the path instead.</param>
    /// <param name="startBlock">"Start now" on the server; tests record the id instead.</param>
    /// <param name="skipBlock">"Not this one" on the server; tests record the id instead.</param>
    /// <param name="zone">Where the time chime's "today" ends; tests pin it.</param>
    /// <param name="capture">"Capture a thought" on a drift toast; tests count it.</param>
    /// <param name="reportBreak">A started break changed; tests record the reports.</param>
    /// <param name="resume">"Resume" on a pause reminder; tests count it.</param>
    /// <param name="reportAway">An answered absence; tests record the answers.</param>
    /// <param name="readAway">The server's account of an absence; tests answer it.</param>
    /// <param name="noteStop">"Note where I stopped" on a block-end heads-up; tests record the block.</param>
    /// <param name="microphoneInUse">
    /// Whether an app holds the microphone (a registry read); tests answer it, and without it nothing does — the real
    /// microphone must not decide a test.
    /// </param>
    /// <param name="isWindowOpen">Whether a window the user was in is still open; tests answer it. Null: every one is.</param>
    /// <param name="bringBack">"Back to it": brings a window to the front; tests record the handle. Null brings nothing.</param>
    internal NudgeService(AppConfig config, SynchronizationContext? uiContext,
        Func<Action<NudgeActivation>, INudgeNotifier> createNotifier, Action<Uri> openInBrowser, string driftStatePath,
        Action? signIn = null, Action<string>? openFolder = null, Func<long, Task<bool>>? startBlock = null,
        Func<long, Task<bool>>? skipBlock = null, TimeZoneInfo? zone = null, Action? capture = null,
        Action<BreakReport>? reportBreak = null, Action? resume = null, Action<AwayAnswered>? reportAway = null,
        Func<DateTime, DateTime, CancellationToken, Task<AwayKnown?>>? readAway = null, Action<PlannedBlock>? noteStop = null,
        Func<bool>? microphoneInUse = null, Func<ResumeWindow, bool>? isWindowOpen = null, Func<nint, bool>? bringBack = null)
    {
        _microphoneInUse = microphoneInUse ?? (() => false);
        _isWindowOpen = isWindowOpen ?? (_ => true);
        _bringBack = bringBack ?? (_ => false);
        _capture = capture;
        _noteStop = noteStop;
        _resume = resume;
        _reportBreak = reportBreak;
        _reportAway = reportAway;
        _readAway = readAway;
        _chime = new ChimeSchedule(zone ?? TimeZoneInfo.Local);
        _chimeStatePath = Path.Combine(Path.GetDirectoryName(driftStatePath)!, ChimeStateFileName);
        if (LoadState<ChimeState>(_chimeStatePath, "time chime") is { } chime) _chime.Restore(chime);
        _config = config;
        _uiContext = uiContext;
        _openInBrowser = openInBrowser;
        _signIn = signIn;
        _openFolder = openFolder ?? OpenFolder;
        _startBlock = startBlock ?? (_ => Task.FromResult(false));
        _skipBlock = skipBlock ?? (_ => Task.FromResult(false));
        _driftStatePath = driftStatePath;
        _rampStatePath = Path.Combine(Path.GetDirectoryName(driftStatePath)!, StartRampStateFileName);
        if (LoadState<DriftState>(_driftStatePath, "drift nudge") is { } drift) _drift.Restore(drift);
        if (LoadState<StartRampState>(_rampStatePath, "start ramp") is { } ramp) _ramp.Restore(ramp);
        _blockEndStatePath = Path.Combine(Path.GetDirectoryName(driftStatePath)!, BlockEndStateFileName);
        if (LoadState<BlockEndState>(_blockEndStatePath, "block-end warning") is { } blockEnd) _blockEnd.Restore(blockEnd);
        _breakTimer = new System.Threading.Timer(_ => OnBreakTimer(DateTime.UtcNow));
        _notifier = createNotifier(OnActivated);
    }

    /// <summary>
    /// The break timer ran out. On a thread-pool thread, where an exception ends the process with nothing flushed — so
    /// guarded like every other way into <see cref="Evaluate"/> (review L9).
    /// </summary>
    internal void OnBreakTimer(DateTime nowUtc)
    {
        try
        {
            Evaluate(nowUtc);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Break timer evaluation failed");
        }
    }

    /// <summary>
    /// One poll, from the poll loop. <paramref name="isPresent"/> is the tracker's own verdict (input, or
    /// sound in the foreground); <paramref name="foreground"/> is null when away or on an ignored window.
    /// <paramref name="awayFromUtc"/> is the instant idle backdating took back from, on the first poll that found the user gone.
    /// <paramref name="foregroundHandle"/> is <paramref name="foreground"/>'s window, and <paramref name="callApps"/> the processes
    /// this poll saw holding the microphone — for the resume (prompt 28), which points back at a window.
    /// </summary>
    public void OnPoll(DateTime nowUtc, TimeSpan maxObservedGap, bool isLocked, bool isPresent, ActivitySample? foreground,
        DateTime? awayFromUtc = null, nint foregroundHandle = 0, IReadOnlyCollection<string>? callApps = null)
    {
        try
        {
            var settings = NudgeSettings.From(_config);
            var resumeOn = _config.ResumeEnabled;
            var awayOn = _config.AwayReturnEnabled;
            lock (_lock)
            {
                var present = isPresent || (!isLocked && IsMicrophoneInUse(nowUtc));
                var app = present ? foreground : null;
                if (present && !isLocked) _presentUtc = nowUtc;

                // Before the hyperfocus policy sees the poll: the return ends a started break there.
                var absence = _away.Record(nowUtc, present && !isLocked, awayFromUtc, _policy.InStartedBreak, maxObservedGap);

                _policy.MaxObservedGap = maxObservedGap;
                _policy.Record(nowUtc, present,
                    app is null ? null : $"{app.ProcessName}|{app.ExecutablePath}",
                    app is null ? null : app.ProductName ?? app.ProcessName,
                    settings);

                // After the hyperfocus policy: the poll that ends a started break is the one the resume sees it end on. A locked
                // screen says nothing about a call; with the switch off the microphone isn't read for it.
                _backToIt.Record(nowUtc, isLocked ? null : ResumeWindow.From(app, foregroundHandle),
                    isLocked ? null : resumeOn && IsMicrophoneInUse(nowUtc), callApps ?? [], _policy.InStartedBreak, maxObservedGap);
                if (absence is { } away) _backToIt.AbsenceEnded(away.FromUtc, away.ToUtc, askedAbout: awayOn);
            }

            Evaluate(nowUtc);
        }
        catch (Exception ex)
        {
            // A failed nudge must never cost a tracked minute: the caller's catch would report a poll error.
            _log.Error(ex, "Nudge evaluation failed");
        }
    }

    /// <summary>
    /// One minute the server stored, with what it resolved to and, from a server that says, the plan around it — from the
    /// send loop, oldest first but for a window it went past after a server error (<see cref="SendRetryPolicy"/>). A backlog
    /// minute is ignored by the policies: it says nothing about now; so is one older than a minute already seen.
    /// </summary>
    public void OnMinuteResolved(DateTime nowUtc, MinuteVerdict minute, PlanView? plan = null)
    {
        try
        {
            var chimeSettings = ChimeSettings.From(_config);
            lock (_lock)
            {
                _drift.Record(nowUtc, minute);
                _driftChanged = true;
                if (plan is not null)
                {
                    _ramp.Record(nowUtc, plan);
                    _blockEnd.Record(nowUtc, plan);
                    _away.RecordPlan(plan);
                }
                _chime.Record(nowUtc, minute, chimeSettings);
                _chimeChanged = true;
            }
            Evaluate(nowUtc);
        }
        catch (Exception ex)
        {
            // A failed nudge must never cost a sent minute: the send loop would retry a window already stored.
            _log.Error(ex, "Drift evaluation failed");
        }
    }

    /// <summary>
    /// How the tracker is doing at getting minutes to the server, from the tray's timer (the UI thread). Not a nudge:
    /// it is not fed by the poll loop, so it keeps working through a pause — the policy itself holds the notice back
    /// while paused — and it ignores the quiet conditions (Windows holds toasts under full screen on its own).
    /// </summary>
    public void OnUploadStatus(DateTime nowUtc, UploadSnapshot snapshot)
    {
        try
        {
            UploadHealthChange change;
            lock (_lock) change = _upload.Evaluate(nowUtc, snapshot, _config.UploadNoticesEnabled);

            if (change.Withdraw) _notifier.Remove(NudgeKind.UploadHealth);
            if (change.Show is not { } notice) return;

            // Counts only: nothing the user wrote is ever in an upload notice, or in its log line.
            _log.Information("Upload notice {Problem}: {Pending} min waiting, {Dropped} dropped", notice.Problem, notice.PendingWindows, notice.Dropped);
            _notifier.Show(new Nudge(1, NudgeKind.UploadHealth, notice.StalledFor, null, Upload: notice));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Upload health evaluation failed");
        }
    }

    /// <summary>
    /// Whether recording itself is working, from the tray's timer (the UI thread) — never from the poll loop, whose health is
    /// the question (<see cref="RecordingHealthPolicy"/>). Not a nudge: no quiet conditions; the upload notices' switch.
    /// </summary>
    public void OnRecordingStatus(DateTime nowUtc, RecordingSnapshot snapshot)
    {
        try
        {
            RecordingHealthChange change;
            lock (_lock) change = _recording.Evaluate(nowUtc, snapshot, _config.UploadNoticesEnabled);

            if (change.Withdraw) _notifier.Remove(NudgeKind.RecordingHealth);
            if (change.Show is not { } notice) return;

            _log.Warning("Recording notice {Problem} after {Minutes} min", notice.Problem, (int)notice.For.TotalMinutes);
            _notifier.Show(new Nudge(1, NudgeKind.RecordingHealth, notice.For, null, Recording: notice));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Recording health evaluation failed");
        }
    }

    /// <summary>
    /// Whether a pause "until I resume" has gone on long enough to say so, from the tray's timer (the UI thread) — the poll
    /// loop is stopped while paused. Not a nudge: no quiet conditions, its own switch (<see cref="PauseReminderPolicy"/>).
    /// </summary>
    public void OnPauseStatus(DateTime nowUtc, PauseSnapshot snapshot)
    {
        try
        {
            PauseReminderChange change;
            lock (_lock)
            {
                change = _pause.Evaluate(nowUtc, snapshot, _config.PauseRemindersEnabled);
                // A pause is not an absence: the gap it leaves in the polls is never asked about, nor measured for a resume.
                if (snapshot.PausedUntilUtc is not null)
                {
                    _away.Forget();
                    _backToIt.Forget();
                }
            }

            if (change.Withdraw) _notifier.Remove(NudgeKind.PauseReminder);
            if (change.Show is not { } pausedFor) return;

            _log.Information("Pause reminder after {Hours} h", (int)pausedFor.TotalHours);
            _notifier.Show(new Nudge(1, NudgeKind.PauseReminder, pausedFor, null));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Pause reminder evaluation failed");
        }
    }

    /// <summary>The tray's start-up balloon said the tracker is paused: it counts as a pause reminder.</summary>
    public void OnPauseAnnounced(DateTime nowUtc, PauseSnapshot snapshot)
    {
        lock (_lock) _pause.Announced(nowUtc, snapshot);
    }

    /// <summary>
    /// The evening invite to map today's unmapped time, from <see cref="UnmappedReviewService"/> on the send loop's thread.
    /// Not a nudge: no quiet conditions (Windows holds toasts itself) and no pause of its own to honour — the service
    /// already stayed quiet while tracking was paused.
    /// </summary>
    public void ShowUnmappedReview(UnmappedInvite invite)
    {
        try
        {
            _review = invite;
            _notifier.Show(new Nudge(1, NudgeKind.UnmappedReview, invite.Unmapped, null, Review: invite));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Evening review invite failed");
        }
    }

    public NudgeStatus GetStatus()
    {
        lock (_lock) return _policy.GetStatus(DateTime.UtcNow);
    }

    /// <summary>
    /// The today-breakdown keys the server last called a distraction, with their names: the tray and Settings show them as
    /// chimed before anything is ticked. Names are user-authored.
    /// </summary>
    public IReadOnlyDictionary<string, string> GetChimeDistractions()
    {
        lock (_lock) return _chime.Distractions;
    }

    /// <summary>Shows a nudge of <paramref name="kind"/> right away, with working buttons. For trying toasts by hand.</summary>
    public void ShowTest(NudgeKind kind)
    {
        Nudge nudge;
        lock (_lock)
            nudge = kind switch
            {
                NudgeKind.Drift => _drift.IssueForTest(DateTime.UtcNow),
                NudgeKind.StartRamp => _ramp.IssueForTest(DateTime.UtcNow),
                NudgeKind.BlockEnd => _blockEnd.IssueForTest(DateTime.UtcNow),
                NudgeKind.AwayReturn => _away.IssueForTest(DateTime.UtcNow),
                NudgeKind.Resume => _backToIt.IssueForTest(DateTime.UtcNow),
                NudgeKind.TimeChime => _chime.IssueForTest(),
                NudgeKind.UploadHealth => new Nudge(1, kind, TimeSpan.FromHours(26), null,
                    Upload: new UploadNotice(UploadProblem.Stalled, 90, TimeSpan.FromHours(26), 0)),
                NudgeKind.PauseReminder => new Nudge(1, kind, TimeSpan.FromHours(4), null),
                NudgeKind.RecordingHealth => new Nudge(1, kind, TimeSpan.FromMinutes(12), null,
                    Recording: new RecordingNotice(RecordingProblem.PollFailing, TimeSpan.FromMinutes(12))),
                NudgeKind.UnmappedReview => new Nudge(1, kind, TimeSpan.FromMinutes(130), null, Review: new UnmappedInvite(
                    TimeSpan.FromMinutes(130), [new InviteApp("Discord", TimeSpan.FromMinutes(50), false), new InviteApp("Chrome", TimeSpan.FromMinutes(30), true)], 1)),
                _ => _policy.IssueForTest(kind, DateTime.UtcNow)
            };
        _notifier.Show(nudge);
    }

    /// <remarks>
    /// The three families keep <see cref="HyperfocusPolicy.MinGapBetweenKinds"/> apart, the way the hyperfocus kinds keep
    /// apart among themselves: a due one is held, like under a quiet condition, rather than two toasts landing a minute
    /// apart. The start ramp goes first — a block's start is the one moment that won't come again. The break-over nudge is
    /// exempt, as it is from quiet conditions — the user set it.
    /// <para>
    /// The time chime is outside that gap: it holds no family and none holds it — a chime held 10 min would say the wrong
    /// number. It only waits for a pass in which no other toast was shown, which is the next poll.
    /// </para>
    /// <para>
    /// So is the block-end heads-up, for the same reason and one more: the next block's start ramp comes five minutes after
    /// it, and a gap would make the ramp late. It waits for a pass with no other toast, and goes before the chime. When it
    /// names a next block starting right after, the ramp is told (<see cref="StartRampPolicy.Announce"/>) and waits a few
    /// minutes into that block instead of asking at its start.
    /// </para>
    /// </remarks>
    private void Evaluate(DateTime nowUtc)
    {
        Nudge? ramp;
        Nudge? nudge;
        Nudge? drift;
        Nudge? away = null;
        Nudge? resume = null;
        Nudge? blockEnd = null;
        Nudge? chime = null;
        ChimeState? chimeState = null;
        IReadOnlyList<NudgeKind> withdrawn;
        bool driftWithdrawn;
        bool rampWithdrawn;
        bool blockEndWithdrawn;
        bool awayWithdrawn;
        bool resumeWithdrawn;
        DateTime? breakEndsUtc;
        BreakReport? breakReport;
        DriftState? driftState = null;
        StartRampState? rampState = null;
        BlockEndState? blockEndState = null;
        long snapshotNumber;

        var settings = NudgeSettings.From(_config);
        var driftSettings = DriftSettings.From(_config);
        var rampSettings = StartRampSettings.From(_config);
        var blockEndSettings = BlockEndSettings.From(_config);
        var chimeSettings = ChimeSettings.From(_config);
        var awaySettings = AwaySettings.From(_config);
        var resumeSettings = ResumeSettings.From(_config);
        lock (_lock)
        {
            ramp = _ramp.TakeDue(nowUtc, rampSettings, nowUtc - _presentUtc <= RampPresentFor,
                () => IsQuiet(nowUtc) || IsWithinGap(_hyperfocusShownUtc, nowUtc) || IsWithinGap(_driftShownUtc, nowUtc),
                out var rampChanged);
            _rampChanged |= rampChanged;
            if (ramp is not null) _rampShownUtc = nowUtc;

            nudge = _policy.TakeDue(nowUtc, settings,
                () => IsQuiet(nowUtc) || IsWithinGap(_driftShownUtc, nowUtc) || IsWithinGap(_rampShownUtc, nowUtc));
            if (nudge is not null) _hyperfocusShownUtc = nowUtc;

            drift = _drift.TakeDue(nowUtc, driftSettings,
                () => IsQuiet(nowUtc) || IsWithinGap(_hyperfocusShownUtc, nowUtc) || IsWithinGap(_rampShownUtc, nowUtc));
            if (drift is not null)
            {
                _driftShownUtc = nowUtc;
                _driftChanged = true;
            }

            // The away question keeps no gap to the families and none holds it: it waits only for a pass with no other toast.
            if (ramp is null && nudge is null && drift is null)
                away = _away.TakeDue(nowUtc, awaySettings, nowUtc - _presentUtc <= RampPresentFor, () => IsQuiet(nowUtc));

            // "Back to what you were doing" (prompt 28). A block starting wins — the ramp sends the user somewhere new — so a
            // resume due within the gap after a ramp is dropped. After an absence the away question asks about, the window
            // rides on that toast. Otherwise its own toast, like the away question: no gap, a pass with no other toast, before
            // the block-end heads-up and the chime.
            if (IsWithinGap(_rampShownUtc, nowUtc))
                _backToIt.BlockStarting();
            if (away is not null && _backToIt.TakeForAway(away.Id, nowUtc, resumeSettings, _isWindowOpen) is { } carried)
                away = _away.WithResume(away, carried);
            if (ramp is null && nudge is null && drift is null && away is null)
                resume = _backToIt.TakeDue(nowUtc, resumeSettings, nowUtc - _presentUtc <= RampPresentFor, () => IsQuiet(nowUtc),
                    _isWindowOpen);

            if (ramp is null && nudge is null && drift is null && away is null && resume is null)
            {
                blockEnd = _blockEnd.TakeDue(nowUtc, blockEndSettings, nowUtc - _presentUtc <= RampPresentFor,
                    () => IsQuiet(nowUtc), out var blockEndChanged);
                _blockEndChanged |= blockEndChanged;
                if (blockEnd?.BlockEnd is { } named && BlockEndPolicy.HandsOverTo(named) is { } nextId)
                    _rampChanged |= _ramp.Announce(nextId, nowUtc);
            }

            if (ramp is null && nudge is null && drift is null && away is null && resume is null && blockEnd is null)
            {
                chime = _chime.TakeDue(nowUtc, chimeSettings, () => IsQuiet(nowUtc), out var chimeChanged);
                _chimeChanged |= chimeChanged;
            }

            withdrawn = _policy.TakeWithdrawn();
            driftWithdrawn = _drift.TakeWithdrawn();
            rampWithdrawn = _ramp.TakeWithdrawn();
            blockEndWithdrawn = _blockEnd.TakeWithdrawn();
            awayWithdrawn = _away.TakeWithdrawn();
            resumeWithdrawn = _backToIt.TakeWithdrawn();
            breakEndsUtc = _policy.GetStatus(nowUtc).BreakEndsUtc;
            // Taken here, where every change lands: a poll (back at the desk) and a press (started, 5 more, I'm back) both evaluate.
            breakReport = _policy.TakeBreakReport();

            if (_driftChanged)
            {
                driftState = _drift.Snapshot();
                _driftChanged = false;
            }
            if (_rampChanged)
            {
                rampState = _ramp.Snapshot();
                _rampChanged = false;
            }
            if (_blockEndChanged)
            {
                blockEndState = _blockEnd.Snapshot();
                _blockEndChanged = false;
            }
            if (_chimeChanged)
            {
                chimeState = _chime.Snapshot();
                _chimeChanged = false;
            }

            // Written outside the lock, so another thread's later snapshot may get to the disk first.
            snapshotNumber = ++_snapshotNumber;
        }

        if (driftState is not null) SaveState(_driftStatePath, driftState, snapshotNumber, "drift nudge");
        if (rampState is not null) SaveState(_rampStatePath, rampState, snapshotNumber, "start ramp");
        if (blockEndState is not null) SaveState(_blockEndStatePath, blockEndState, snapshotNumber, "block-end warning");
        if (chimeState is not null) SaveState(_chimeStatePath, chimeState, snapshotNumber, "time chime");

        foreach (var kind in withdrawn) _notifier.Remove(kind);
        if (driftWithdrawn) _notifier.Remove(NudgeKind.Drift);
        if (rampWithdrawn) _notifier.Remove(NudgeKind.StartRamp);
        if (blockEndWithdrawn) _notifier.Remove(NudgeKind.BlockEnd);
        if (awayWithdrawn) _notifier.Remove(NudgeKind.AwayReturn);
        if (resumeWithdrawn) _notifier.Remove(NudgeKind.Resume);

        if (ramp is not null)
        {
            // No name: the planned activity is the user's own words.
            _log.Information("Start ramp for block {PlannerTaskId}, {LateMinutes} min after its start",
                ramp.StartRamp!.PlannerTaskId, (int)ramp.StartRamp.LateBy.TotalMinutes);
            _notifier.Show(ramp);
        }

        if (nudge is not null)
        {
            _log.Information("Nudge {Kind} after {Minutes} min", nudge.Kind, (int)nudge.Length.TotalMinutes);
            _notifier.Show(nudge);
        }

        if (drift is not null)
        {
            // No names: the planned activity and what the time went to are both the user's own words.
            _log.Information("Nudge {Kind} after {Minutes} min off plan", drift.Kind, (int)drift.Length.TotalMinutes);
            _notifier.Show(drift);
        }

        if (away is not null)
        {
            // No names: the answers are the user's own words.
            _log.Information("Away question after {Minutes} min away, {Answers} answer(s){Resume}", (int)away.Length.TotalMinutes,
                away.Away!.Answers.Count, away.Away.Resume is null ? "" : ", with the window before it");
            if (_readAway is null) _notifier.Show(away);
            else AwayShown = Task.Run(() => ShowAwayAsync(away)); // the read never holds up the poll loop
        }

        if (resume is not null)
        {
            // No title, no app: the window is the user's.
            _log.Information("Back-to-it after a {Trigger}, {Minutes} min in the window before it", resume.Resume!.Trigger,
                (int)resume.Length.TotalMinutes);
            _notifier.Show(resume);
        }

        if (blockEnd is not null)
        {
            // No names: the block and the next one are the user's own words.
            _log.Information("Block-end warning for block {PlannerTaskId}, {LeftMinutes} min before its end",
                blockEnd.BlockEnd!.PlannerTaskId, (int)Math.Round(blockEnd.BlockEnd.Left.TotalMinutes));
            _notifier.Show(blockEnd);
        }

        if (chime is not null)
        {
            // No name: what the time went to is the user's own words.
            _log.Information("Time chime at {Minutes} min", (int)chime.Length.TotalMinutes);
            _notifier.Show(chime);
        }

        if (breakReport is not null)
        {
            _log.Information("Break {Change}, timer to {PlannedEnd:HH:mm} UTC",
                breakReport.EndedUtc is null ? "running" : "ended", breakReport.PlannedEndUtc);
            _reportBreak?.Invoke(breakReport);
        }

        ScheduleBreakTimer(breakEndsUtc, nowUtc);
    }

    /// <summary>
    /// Wakes <see cref="Evaluate"/> when the break timer runs out. Only a timer still to run: one past its end is held (the
    /// user is away), and the next poll — the one that sees them back — decides.
    /// </summary>
    private void ScheduleBreakTimer(DateTime? breakEndsUtc, DateTime nowUtc)
    {
        try
        {
            if (breakEndsUtc is { } ends && ends > nowUtc)
            {
                _breakTimer.Change(ends - nowUtc + TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
            }
            else
            {
                _breakTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
        catch (ObjectDisposedException) { /* exiting */ }
    }

    /// <summary>Called under <see cref="_lock"/>, and only when a stretch nudge is due.</summary>
    private bool IsQuiet(DateTime nowUtc)
    {
        // The user's own "Quiet nudges for…" first: it costs no Win32 call.
        var reason = QuietNudges.IsOn(_config.NudgesQuietUntilUtc, nowUtc) ? "nudges quiet by choice"
            : _config.QuietWhenFullscreen && Win32.IsShellHoldingNotifications() ? "full screen or presenting"
            : _config.QuietWhenMicrophoneInUse && IsMicrophoneInUse(nowUtc) ? "microphone in use"
            : null;

        if (reason is not null && reason != _quietReason)
            _log.Information("Holding a nudge back: {Reason}", reason);
        _quietReason = reason;

        return reason is not null;
    }

    /// <summary>A registry walk, so cached for a few seconds. Called under <see cref="_lock"/>.</summary>
    private bool IsMicrophoneInUse(DateTime nowUtc)
    {
        if (nowUtc - _microphoneCheckedUtc >= MicrophoneCheckEvery || nowUtc < _microphoneCheckedUtc)
        {
            _isMicrophoneInUse = _microphoneInUse();
            _microphoneCheckedUtc = nowUtc;
        }
        return _isMicrophoneInUse;
    }

    /// <summary>A button press, from the notifier's thread-pool thread (or a test).</summary>
    internal void OnActivated(NudgeActivation activation)
    {
        if (_uiContext is null) Handle(activation);
        else _uiContext.Post(_ => Handle(activation), null);
    }

    private void Handle(NudgeActivation activation)
    {
        try
        {
            if (activation.Kind is NudgeKind.UploadHealth or NudgeKind.RecordingHealth)
            {
                HandleUploadResponse(activation.Response);
                return;
            }

            if (activation.Kind == NudgeKind.UnmappedReview)
            {
                HandleReviewResponse(activation.Response);
                return;
            }

            if (activation.Kind == NudgeKind.PauseReminder)
            {
                HandlePauseResponse(activation.Response);
                return;
            }

            if (activation.Kind == NudgeKind.StartRamp)
            {
                HandleRampResponse(activation);
                return;
            }

            if (activation.Kind == NudgeKind.BlockEnd)
            {
                // OK: nothing to decide, and the press already closed the toast. Turning it off is a Settings switch.
                // "Note where I stopped" (prompt 27) also opens the box for the block ending; the note itself is never logged.
                if (activation.Response == NudgeResponse.NoteStop)
                {
                    PlannedBlock? block;
                    lock (_lock) block = _blockEnd.NoteTarget(activation.NudgeId);
                    _log.Information("Block-end warning {NudgeId}: note where I stopped{Stale}", activation.NudgeId, block is null ? " (no longer current)" : "");
                    if (block is not null) _noteStop?.Invoke(block);
                    return;
                }

                bool wasCurrent;
                lock (_lock) wasCurrent = _blockEnd.Respond(activation.NudgeId);
                _log.Debug("Block-end warning {NudgeId} answered{Stale}", activation.NudgeId, wasCurrent ? "" : " (no longer current)");
                return;
            }

            if (activation.Kind == NudgeKind.TimeChime)
            {
                HandleChimeResponse(activation.Response);
                return;
            }

            if (activation.Kind == NudgeKind.AwayReturn)
            {
                HandleAwayResponse(activation);
                return;
            }

            if (activation.Kind == NudgeKind.Resume)
            {
                HandleResumeResponse(activation);
                return;
            }

            var isDrift = activation.Kind == NudgeKind.Drift;
            if (activation.Response == NudgeResponse.TurnOff)
                TurnOff(isDrift);
            if (activation.Response == NudgeResponse.SwitchPlan)
                OpenPlanner();
            if (activation.Response == NudgeResponse.Capture)
                _capture?.Invoke();

            var nowUtc = DateTime.UtcNow;
            bool isCurrent;
            lock (_lock)
            {
                isCurrent = isDrift
                    ? _drift.Respond(activation.NudgeId, activation.Response, nowUtc)
                    : _policy.Respond(activation.NudgeId, activation.Response, nowUtc, NudgeSettings.From(_config));
                _driftChanged |= isDrift && isCurrent;
            }

            if (isCurrent) _log.Information("Nudge {Kind} answered: {Response}", activation.Kind, activation.Response);
            else _log.Debug("Ignored {Response} on {Kind} nudge {NudgeId}: no longer current", activation.Response, activation.Kind, activation.NudgeId);

            Evaluate(nowUtc); // withdraws toasts and (re)arms the break timer
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Handling a nudge response failed");
        }
    }

    /// <summary>
    /// An upload or recording notice has no policy state to answer to, so a press is acted on whatever notice it came from: a
    /// stale "Sign in" finds the tray already signed in and does nothing, and "Turn off" is the switch it says it is — one for
    /// both, so it takes both toasts away.
    /// </summary>
    private void HandleUploadResponse(NudgeResponse response)
    {
        switch (response)
        {
            case NudgeResponse.SignIn:
                _signIn?.Invoke();
                break;
            case NudgeResponse.OpenLogs:
                _openFolder(Program.LogDirectory);
                break;
            case NudgeResponse.TurnOff when _config.UploadNoticesEnabled:
                _config.UploadNoticesEnabled = false;
                _config.Save();
                _notifier.Remove(NudgeKind.UploadHealth);
                _notifier.Remove(NudgeKind.RecordingHealth);
                _log.Information("Upload and recording notices turned off from a notice");
                break;
        }
    }

    /// <summary>
    /// The evening invite has no state to answer to — the evening was marked handled when it was shown — so either button
    /// just closes the toast, and "Review" first opens the page. Turning the invite off is a Settings switch.
    /// </summary>
    private void HandleReviewResponse(NudgeResponse response)
    {
        if (response == NudgeResponse.Review)
        {
            try
            {
                // A toast answered after a restart has no invite held: today's grid is the honest fallback.
                _openInBrowser(_config.WebAppUri(UnmappedReviewPath(_review?.Date)));
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Could not open the evening review");
            }
        }

        _notifier.Remove(NudgeKind.UnmappedReview);
        _log.Information("Evening review answered: {Response}", response);
    }

    /// <summary>
    /// A pause reminder has no id to check: <b>Resume</b> asks the tray to resume (which does nothing once tracking runs), and
    /// either button closes the toast. Keep paused changes nothing else — the next reminder keeps its distance.
    /// </summary>
    private void HandlePauseResponse(NudgeResponse response)
    {
        if (response == NudgeResponse.Resume) _resume?.Invoke();

        lock (_lock) _pause.Answered();
        _notifier.Remove(NudgeKind.PauseReminder);
        _log.Information("Pause reminder answered: {Response}", response);
    }

    /// <summary>
    /// "Stop for today" on a chime, whichever chime it was on: it is about the day, not about that toast. Turning the chime
    /// off for good is a Settings switch.
    /// </summary>
    private void HandleChimeResponse(NudgeResponse response)
    {
        if (response != NudgeResponse.StopForToday) return;

        var nowUtc = DateTime.UtcNow;
        lock (_lock)
        {
            _chime.StopForToday(nowUtc);
            _chimeChanged = true;
        }
        _notifier.Remove(NudgeKind.TimeChime);
        _log.Information("Time chime stopped for today");
        Evaluate(nowUtc); // saves the state
    }

    /// <summary>
    /// Asks the server what it knows about the absence — at most <see cref="AwayReadTimeout"/> — and shows the toast with it,
    /// or not at all when History already accounts for the time (<see cref="AwayReturnPolicy.Consider"/>). No answer asks as
    /// before. Never throws: it runs on the thread pool.
    /// </summary>
    private async Task ShowAwayAsync(Nudge nudge)
    {
        try
        {
            AwayKnown? known = null;
            using (var timeout = new CancellationTokenSource(AwayReadTimeout))
            {
                try
                {
                    known = await _readAway!(nudge.Away!.FromUtc, nudge.Away.ToUtc, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Debug(ex, "What is known about the absence could not be read — asking without it");
                }
            }

            Nudge? shown;
            lock (_lock) shown = _away.Consider(nudge, known);

            if (shown is not null)
            {
                _notifier.Show(shown);
                return;
            }

            // Without an answer, a null means a newer question replaced this one: nothing of this one's is shown.
            if (known is null) return;

            // Minutes only: what the time was is the user's.
            _log.Information("Away question not asked: {Recorded} of {Minutes} min already recorded",
                known.RecordedSeconds / 60, (int)nudge.Length.TotalMinutes);

            // The question is settled, but the window the user was in before leaving still gets its own toast (prompt 28).
            Nudge? detached;
            lock (_lock) detached = _backToIt.Detach(nudge.Id, DateTime.UtcNow);
            if (detached is not null)
            {
                _log.Information("Back-to-it after a {Trigger}, {Minutes} min in the window before it", detached.Resume!.Trigger,
                    (int)detached.Length.TotalMinutes);
                _notifier.Show(detached);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Away question failed");
        }
    }

    /// <summary>
    /// A press on the away question. An activity goes to the server through <see cref="AwayReporter"/> (the test toast's answers
    /// are not activities, so nothing is sent for them); <b>Something else</b> opens the web app's manual log with the absence
    /// filled in. A press on a toast no longer current does nothing.
    /// </summary>
    private void HandleAwayResponse(NudgeActivation activation)
    {
        AwayOutcome? outcome;
        lock (_lock) outcome = _away.Respond(activation.NudgeId, activation.Response, activation.Choice, DateTime.UtcNow);

        // "Open thesis.docx" (prompt 28): the question is skipped — the press settled it above — and the window comes back.
        if (activation.Response == NudgeResponse.BackToIt)
        {
            BackTo(activation);
            return;
        }

        if (outcome is null)
        {
            _log.Debug("Ignored {Response} on away question {NudgeId}: no longer current", activation.Response, activation.NudgeId);
            return;
        }

        if (outcome.Answer is { } answer)
        {
            // No name: the activity is the user's own words.
            _log.Information("Away question answered: {Which} activity, {Minutes} min",
                answer.IsPlanned ? "the planned" : "a chosen", (int)(outcome.ToUtc - outcome.FromUtc).TotalMinutes);
            if (answer.ActivityId > 0)
                _reportAway?.Invoke(new AwayAnswered(outcome.FromUtc, outcome.ToUtc, answer.ActivityId));
            return;
        }

        _log.Information("Away question answered: something else");
        try
        {
            _openInBrowser(_config.WebAppUri(ManualLogPath(outcome.FromUtc, outcome.ToUtc)));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not open the manual log");
        }
    }

    /// <summary>
    /// A press on the resume's own toast: <b>Back to it</b> brings the window back, <b>Not now</b> only closes it, <b>Turn
    /// off</b> switches the resume off (the away question stays on) and closes it.
    /// </summary>
    private void HandleResumeResponse(NudgeActivation activation)
    {
        if (activation.Response == NudgeResponse.TurnOff && _config.ResumeEnabled)
        {
            _config.ResumeEnabled = false;
            _config.Save();
            _log.Information("Back-to-it notices turned off from a notice");
        }

        BackTo(activation);
    }

    /// <summary>
    /// Settles the resume a press came from and, for Back to it, brings its window to the front — on the UI thread, where a
    /// press is handled. The window is checked again first: a handle reused by another app must not be raised. Logs say
    /// whether it came, never which window.
    /// </summary>
    private void BackTo(NudgeActivation activation)
    {
        ResumeWindow? window;
        lock (_lock) window = _backToIt.Respond(activation.Kind, activation.NudgeId, activation.Response, DateTime.UtcNow);

        if (window is null)
        {
            _log.Debug("Back-to-it {NudgeId} on {Kind} answered: {Response}", activation.NudgeId, activation.Kind, activation.Response);
            return;
        }

        var brought = _isWindowOpen(window) && _bringBack(window.Handle);
        _log.Information("Back to it: the window {Outcome}", brought ? "came to the front" : "is gone or kept from the front");
    }

    /// <summary>
    /// A press on a start-ramp toast. <b>Start now</b> starts the block on the server and opens its timer in the web app,
    /// side by side: the browser does not wait for the server, and the server's start counts even if the browser never
    /// gets there. <b>Not this one</b> also ends drift nudges in the block and cancels it on the server, so the planner
    /// doesn't announce it as missed; offline, the local half still stands. <b>In 2 minutes</b> is the policy's alone.
    /// </summary>
    private void HandleRampResponse(NudgeActivation activation)
    {
        var nowUtc = DateTime.UtcNow;
        PlannedBlock? block;
        lock (_lock)
        {
            block = _ramp.Respond(activation.NudgeId, activation.Response, nowUtc, out var changed);
            _rampChanged |= changed;
            if (block is not null && activation.Response == NudgeResponse.NotThisOne)
            {
                _drift.QuietBlock(block.PlannerTaskId);
                _driftChanged = true;
            }
        }

        if (block is null)
        {
            _log.Debug("Ignored {Response} on start ramp {NudgeId}: no longer current", activation.Response, activation.NudgeId);
            return;
        }

        _log.Information("Start ramp for block {PlannerTaskId} answered: {Response}", block.PlannerTaskId, activation.Response);
        if (activation.Response == NudgeResponse.StartNow) StartNow(block.PlannerTaskId);
        if (activation.Response == NudgeResponse.NotThisOne) TellServer(_skipBlock, "skipped", block.PlannerTaskId);

        Evaluate(nowUtc); // saves the state, withdraws a drift toast for a block now quiet
    }

    /// <summary>
    /// Fire and forget: a button press never waits on the network. The test toast's block is not a planner task, so nothing
    /// is sent for it.
    /// </summary>
    private void TellServer(Func<long, Task<bool>> call, string done, long plannerTaskId)
    {
        if (plannerTaskId <= 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!await call(plannerTaskId))
                    _log.Information("Block {PlannerTaskId} was not {Done} on the server", plannerTaskId, done);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Block {PlannerTaskId} could not be {Done}", plannerTaskId, done);
            }
        });
    }

    private void StartNow(long plannerTaskId)
    {
        TellServer(_startBlock, "started", plannerTaskId);

        try
        {
            _openInBrowser(_config.WebAppUri(TrackPath(plannerTaskId)));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not open the block's timer");
        }
    }

    /// <summary>"Turn off" switches off the kind it was pressed on: a drift toast doesn't silence hyperfocus nudges.</summary>
    private void TurnOff(bool isDrift)
    {
        if (isDrift ? !_config.DriftNudgesEnabled : !_config.HyperfocusNudgesEnabled) return;

        if (isDrift) _config.DriftNudgesEnabled = false;
        else _config.HyperfocusNudgesEnabled = false;
        _config.Save();
        _log.Information("{Which} nudges turned off from a nudge", isDrift ? "Drift" : "Hyperfocus");
    }

    private void OpenPlanner()
    {
        try
        {
            _openInBrowser(_config.WebAppUri(PlannerPath));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not open the planner");
        }
    }

    private static void OpenInBrowser(Uri uri) =>
        Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private static bool IsWithinGap(DateTime? shownUtc, DateTime nowUtc) =>
        shownUtc is { } shown && nowUtc - shown < HyperfocusPolicy.MinGapBetweenKinds;

    /// <param name="what">The policy, for the log.</param>
    private T? LoadState<T>(string path, string what) where T : class
    {
        var read = JsonFile.TryRead<T>(path);
        if (read.Status is JsonFileStatus.Unreadable or JsonFileStatus.CouldNotOpen)
            _log.Warning(read.Error, "Could not read the {What}'s saved state ({Status}) — starting afresh", what, read.Status);
        return read.Value;
    }

    /// <summary>Never throws: a failed save costs at most a repeated nudge after a restart.</summary>
    private void SaveState<T>(string path, T state, long snapshotNumber, string what)
    {
        try
        {
            _stateFiles.Write(path, state, snapshotNumber);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not save the {What}'s state", what);
        }
    }

    public void Dispose()
    {
        _breakTimer.Dispose();
        _notifier.Dispose();
    }
}
