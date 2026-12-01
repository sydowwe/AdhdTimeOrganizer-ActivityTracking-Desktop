using System.Diagnostics;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Native;
using Microsoft.Win32;
using Serilog;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <param name="TodayOnThisPc">Today's recorded foreground time on this machine (<see cref="TodayTotal"/>).</param>
/// <param name="LastResolved">The newest minute the server stored, with what it resolved to; null before the first, or from an old server.</param>
/// <param name="Coverage">The mapping coverage behind the "map these apps" prompt; null unless drift nudges are on and it has been fetched.</param>
/// <param name="OldestPendingUtc">When the oldest unsent window began, leaving out the held-back ones (<paramref name="HeldBackWindows"/>);
/// null with an empty outbox. Unlike <paramref name="LastSentUtc"/> it survives a restart.</param>
/// <param name="RejectedWindows">Windows the server refused and the tracker dropped since it started — each one a lost minute.</param>
/// <param name="ExpiredWindows">Windows deleted unsent past the 30-day outbox retention since the tracker started — lost minutes too,
/// counted with <paramref name="RejectedWindows"/> wherever "dropped" is said.</param>
/// <param name="HeldBackWindows">Windows the server failed on repeatedly while others went (<see cref="SendRetryPolicy"/>): still
/// pending and still tried, less often; in <paramref name="PendingWindows"/>, not in <paramref name="OldestPendingUtc"/>.</param>
/// <param name="LastStatusCode">The last heartbeat's answer; null when it got none (offline). Says <i>why</i> a retry waits.</param>
/// <param name="PollFailingSinceUtc">The first failure of the current run of failed poll-loop passes; null once a poll completes.</param>
/// <param name="LastPollUtc">The last poll that completed, or when the loop started before its first; null before any start.</param>
/// <param name="UnrecordedFor">Recordable time credited since the last window was queued (<see cref="RecordingSnapshot.UnrecordedFor"/>).</param>
public sealed record TrackerStatus(
    bool IsRunning,
    bool IsLocked,
    int PendingWindows,
    DateTime? LastSentUtc,
    SendResult? LastSendResult,
    string? LastPollError,
    DateTime? PausedUntilUtc = null,
    TimeSpan TodayOnThisPc = default,
    ResolvedMinute? LastResolved = null,
    TrackerCoverage? Coverage = null,
    DateTime? OldestPendingUtc = null,
    int RejectedWindows = 0,
    int? LastStatusCode = null,
    DateTime? PollFailingSinceUtc = null,
    DateTime? LastPollUtc = null,
    TimeSpan UnrecordedFor = default,
    int ExpiredWindows = 0,
    int HeldBackWindows = 0)
{
    /// <summary>Lost minutes since start: refused by the server, or deleted unsent past the retention.</summary>
    public int DroppedWindows => RejectedWindows + ExpiredWindows;
}

/// <summary>A minute the server stored and what it said about it.</summary>
public sealed record ResolvedMinute(DateTime WindowStartUtc, HeartbeatResponse Response);

/// <summary>
/// Follows the window in front from events and polls the rest of the desktop, folds both into minute windows, persists
/// each finished window to the outbox and sends the outbox.
/// </summary>
/// <remarks>
/// Recording and sending are independent: pausing tracking stops the poll loop only, and the send loop
/// runs for the app's lifetime, so windows recorded before a pause — or while offline or signed out —
/// still go out. Nothing here touches UI objects; the tray reads <see cref="GetStatus"/> on its own
/// thread. (A status event raised from the poll thread used to set <c>NotifyIcon.Text</c> directly,
/// and an over-long error message there threw out of the poll loop's own catch and ended tracking
/// silently.)
/// </remarks>
public sealed class ActivityTrackerService : IDisposable
{
    private static readonly TimeSpan OutboxRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan TrackerRulesRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CoverageRefreshInterval = TimeSpan.FromHours(1);
    private const int WindowsPerSendPass = 50;
    private static readonly TimeSpan MicrophoneCheckInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MinForegroundChangeSpacing = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// A window is sent its minute plus the hold-back after it starts, and the tray's "now" and the drift nudge only use
    /// a minute younger than <see cref="DriftPolicy.FreshFor"/> (3 min). The newest minute must still be that young when
    /// the next one arrives: one minute, this, another minute and a poll fit in three. A longer hold-back would leave
    /// both blank for part of every minute — or, past a minute, for good.
    /// </summary>
    internal static readonly TimeSpan MaxHoldBack = TimeSpan.FromSeconds(50);

    private readonly AppConfig _config;
    private readonly ApiClient _apiClient;
    private readonly OutboxStore _outbox;
    private readonly TodayTotal _today;
    private readonly NudgeService? _nudges;
    private readonly ILogger _log = Log.ForContext<ActivityTrackerService>();

    private readonly Lock _lock = new();
    private readonly ActivityRecorder _recorder;
    private readonly PrivacyFilter _privacy = new();      // poll loop only
    private readonly PrivacyFilter _mappingPrivacy = new(); // UI thread only: "This is…"
    private readonly TrackerRules _trackerRules = new();      // filtered on the send loop only
    private readonly UnmappedReviewService _review;       // ticked on the send loop only
    private readonly PauseKeepAlive _keepAlive = new();   // send loop only
    private readonly SendRetryPolicy _retry = new();      // send loop only; what others need is published below

    // Published by the send loop after each pass, for the poll loop's wake and the tray's status.
    private volatile bool _sendBackingOff;
    private volatile DateTime[] _heldBack = [];
    private bool _wokenOnPurpose; // set by RequestSend, taken by the send loop
    private readonly CaptureQueue? _captureQueue;
    private readonly CaptureDelivery? _captureDelivery;   // ticked on the send loop

    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _sendSignal = new(0, 1);
    private readonly Task _sendTask;
    private int _sendPassesStarted;
    private int _sendPassesFinished;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;

    private volatile bool _isLocked;
    private volatile string? _lastPollError;

    // For RecordingHealthPolicy, read by the tray's timer. UTC ticks, 0 = none: a DateTime? can tear across threads.
    private long _pollFailingSinceTicks; // set by the first failed pass, cleared only by a poll that completes
    private long _lastPollTicks;         // the last completed poll, or the loop's start
    private long _unrecordedTicks;       // recordable time credited since the last window was queued

    private DateTime? _lastSentUtc;
    private SendResult? _lastSendResult;
    private int? _lastStatusCode;
    private ResolvedMinute? _lastResolved;
    private int _rejectedWindows;

    // Send loop only, except the reset on sign-out / a settings change (both just make the next pass fetch).
    private TrackerCoverage? _coverage;
    private DateTime _coverageCheckedUtc = DateTime.MinValue;
    private bool _coverageNotSupported;

    public bool IsRunning => _pollCts is { IsCancellationRequested: false };

    public ActivityTrackerService(AppConfig config, ApiClient apiClient, NudgeService? nudges)
        : this(config, apiClient, new OutboxStore(OutboxStore.DefaultDirectory, OutboxRetention),
            new TodayTotal(TodayTotal.DefaultPath, TimeZoneInfo.Local), nudges, new UnmappedReviewStore(UnmappedReviewStore.DefaultPath),
            new CaptureQueue(CaptureQueue.DefaultDirectory))
    {
    }

    /// <param name="reviewStore">Where the last handled evening is kept; null keeps it in memory, which is what tests want.</param>
    /// <param name="captures">Parked thoughts to deliver; null delivers none, so a test never reads the user's real queue.</param>
    public ActivityTrackerService(AppConfig config, ApiClient apiClient, OutboxStore outbox, TodayTotal today, NudgeService? nudges = null,
        UnmappedReviewStore? reviewStore = null, CaptureQueue? captures = null)
    {
        _config = config;
        _apiClient = apiClient;
        _outbox = outbox;
        _today = today;
        _nudges = nudges;
        _captureQueue = captures;
        _captureDelivery = captures is null ? null : new CaptureDelivery(captures, apiClient.SendQueuedAsync);
        _review = new UnmappedReviewService(config, apiClient, reviewStore ?? new UnmappedReviewStore(), invite => nudges?.ShowUnmappedReview(invite), IsPaused);
        var maxCreditedGap = MaxCreditedGapFor(PollInterval);
        _recorder = new ActivityRecorder(maxCreditedGap, HoldBackFor(maxCreditedGap));

        // The server rules are one user's on one server; a sign-out (or a new server URL, which signs out) forgets them.
        // So is what the server last said about the user's minutes and their mapping coverage.
        _apiClient.SignedOut += _trackerRules.Clear;
        _apiClient.SignedOut += ForgetServerAnswers;

        // Subscribed from the UI thread, whose message loop delivers them.
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionEnding += OnSessionEnding;

        _sendTask = Task.Run(() => SendLoopAsync(_lifetimeCts.Token));
    }

    private TimeSpan PollInterval => TimeSpan.FromMilliseconds(ConfigLimits.PollIntervalMs.Clamp(_config.PollIntervalMs));

    public void Start()
    {
        if (IsRunning) return;

        _log.Information(
            "Starting tracker (poll: {PollMs}ms, idle threshold: {IdleS}s, " +
            "min bg window: {MinBg}%, max bg per monitor: {MaxBg}, max passive idle: {PassiveMin}min)",
            _config.PollIntervalMs, _config.IdleThresholdSeconds,
            _config.MinBackgroundWindowPercent, _config.MaxBackgroundWindowsPerMonitor, _config.MaxPassiveIdleMinutes);

        // On the UI thread, which delivers the hook's events (see ForegroundEvents). Without it the poll still sees
        // the foreground, a poll interval at a time, and no switch between two polls.
        if (!ForegroundEvents.Install())
            _log.Warning("Could not hook foreground changes — the foreground is polled only, and switches between polls are missed");

        // The loop is expected to poll from now: a start is not a silence.
        Interlocked.Exchange(ref _lastPollTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref _pollFailingSinceTicks, 0);

        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        _pollTask = Task.Run(() => PollLoopAsync(token));
    }

    public void Stop()
    {
        if (!IsRunning) return;
        _log.Information("Stopping tracker");
        ForegroundEvents.Uninstall();
        _pollCts?.Cancel();
    }

    /// <summary>Whether a pause is in force at <paramref name="utcNow"/> (one past its end has not been resumed yet).</summary>
    public bool IsPaused(DateTime utcNow) => _config.PausedUntilUtc is { } until && until > utcNow;

    /// <summary>
    /// Stops recording until <paramref name="untilUtc"/> (<see cref="DateTime.MaxValue"/>: until <see cref="Resume"/>).
    /// Saved, so a restart in the middle does not start recording early. Sending carries on, as with any pause. Its start
    /// is saved too, and kept when a pause in force gets a new end: recording stopped at the first one.
    /// </summary>
    /// <remarks>
    /// The minute in progress and the held-back seconds go to the outbox now (review L1), like at suspend and exit: kept in
    /// memory they reached the server only at the resume, hours or days late, and a crash in between lost them. The poll loop
    /// is given <see cref="PauseFlushWait"/> to finish a poll first, so nothing it records lands after the flush. A poll-interval
    /// change (<see cref="Stop"/>, then <see cref="Start"/>) does not flush: recording carries on.
    /// </remarks>
    public void Pause(DateTime untilUtc)
    {
        _log.Information("Pausing until {Until}", untilUtc == DateTime.MaxValue ? "resumed" : untilUtc.ToString("O"));
        var now = DateTime.UtcNow;
        _config.PausedSinceUtc = IsPaused(now) ? _config.PausedSinceUtc ?? now : now;
        _config.PausedUntilUtc = untilUtc;
        _config.Save();
        Stop();

        // On the UI thread: briefly. A cancelled poll loop leaves its wait at once; a poll in progress takes milliseconds.
        try { _pollTask?.Wait(PauseFlushWait); } catch (AggregateException) { }
        Flush();
        RequestSend();
    }

    /// <summary>How long <see cref="Pause"/> waits for the poll loop before it flushes.</summary>
    private static readonly TimeSpan PauseFlushWait = TimeSpan.FromSeconds(1);

    public void Resume()
    {
        _config.PausedUntilUtc = null;
        _config.PausedSinceUtc = null;
        _config.Save();
        Start();
    }

    /// <summary>Resumes when a timed pause has run out. Called from the tray's timer; true when it resumed.</summary>
    public bool ResumeIfPauseOver(DateTime utcNow)
    {
        if (_config.PausedUntilUtc is not { } until || until > utcNow) return false;

        _log.Information("Pause over — resuming");
        Resume();
        return true;
    }

    /// <summary>
    /// Persists the minute in progress. Called on exit, suspend and session end — the moments after
    /// which the in-memory part of a minute would otherwise be gone.
    /// </summary>
    public void Flush()
    {
        List<ActivityWindow> windows;
        lock (_lock) windows = _recorder.Flush();

        foreach (var window in windows)
        {
            Queue(window);
            _log.Information("Flushed partial window {WindowStart} ({Count} entries)", window.WindowStart, window.Entries.Count);
        }
    }

    /// <summary>To the outbox, and into today's total: queued time counts, whether or not it has been sent yet.</summary>
    private void Queue(ActivityWindow window)
    {
        _outbox.Save(window);
        Interlocked.Exchange(ref _unrecordedTicks, 0); // stored: recording works
        _today.Add(window.WindowStart, window.Entries.Sum(e => e.ActiveSeconds));
    }

    /// <summary>
    /// Makes the next send pass fetch the mapping coverage again — after drift nudges are turned on, say. A server
    /// found to have no coverage route isn't asked again until the next sign-in.
    /// </summary>
    public void RefreshCoverage()
    {
        _coverageCheckedUtc = DateTime.MinValue;
        RequestSend();
    }

    private void ForgetServerAnswers()
    {
        lock (_lock) _lastResolved = null;
        _coverage = null;
        _coverageCheckedUtc = DateTime.MinValue;
        _coverageNotSupported = false;
        _review.Forget();
    }

    /// <summary>
    /// Wakes the send loop now instead of at its next interval — after signing in, for example — and starts its backoff
    /// again (<see cref="SendRetryPolicy.Woken"/>). A server's <c>Retry-After</c> still holds for the outbox.
    /// </summary>
    public void RequestSend()
    {
        Volatile.Write(ref _wokenOnPurpose, true);
        Signal();
    }

    private void Signal()
    {
        try
        {
            if (_sendSignal.CurrentCount == 0) _sendSignal.Release();
        }
        catch (SemaphoreFullException) { /* already signalled */ }
    }

    /// <summary>
    /// Send-loop passes begun and run to the end (each: captures, outbox, keep-alive, coverage, review). For tests that
    /// assert something did <i>not</i> happen: read <see cref="SendPassesStarted"/>, call <see cref="RequestSend"/>, and
    /// wait for <see cref="SendPassesFinished"/> to pass the number read — a whole pass has then run since the request.
    /// </summary>
    internal int SendPassesStarted => Volatile.Read(ref _sendPassesStarted);

    /// <inheritdoc cref="SendPassesStarted"/>
    internal int SendPassesFinished => Volatile.Read(ref _sendPassesFinished);

    /// <summary>
    /// Parks a thought from the capture box: on disk first, then the send loop is woken to deliver it. False when there was
    /// nothing to park (blank) or no queue. Works paused, offline and signed out alike — the file waits.
    /// </summary>
    public bool Capture(string? text)
    {
        if (_captureQueue is null || _captureDelivery is null) return false;

        var item = _captureQueue.Add(text, DateTime.UtcNow);
        if (item is null) return false;

        _log.Information("Capture {CaptureId} parked ({Length} characters)", item.Id, item.Text.Length);
        _captureDelivery.Wake();
        RequestSend();
        return true;
    }

    /// <summary>
    /// Parks "where I stopped" for a planned block (prompt 27), like a thought: on disk first, then the send loop is woken. False
    /// when there was nothing to park, no real block, or no queue. Logs the block id and the length, never the text.
    /// </summary>
    public bool NoteStop(long plannerTaskId, string? text)
    {
        if (_captureQueue is null || _captureDelivery is null) return false;

        var item = _captureQueue.AddStopNote(plannerTaskId, text, DateTime.UtcNow);
        if (item is null) return false;

        _log.Information("Stop note {CaptureId} for block {PlannerTaskId} parked ({Length} characters)", item.Id, plannerTaskId, item.Text.Length);
        _captureDelivery.Wake();
        RequestSend();
        return true;
    }

    /// <summary>The capture queue's counts, for the tray; null without a queue. A file count only — no text is read out.</summary>
    public CaptureStatus? GetCaptureStatus() => _captureDelivery?.Status();

    /// <summary>How many server rules are held; null before the first download. A count only — the patterns are the user's.</summary>
    public int? ServerRuleCount => _trackerRules.IsKnown ? _trackerRules.Count : null;

    /// <summary>The newest pause keep-alive's outcome, for diagnostics; deliberately not part of <see cref="GetStatus"/>.</summary>
    public KeepAliveAnswer? LastKeepAlive => _keepAlive.LastAnswer;

    public TrackerStatus GetStatus()
    {
        var heldBack = _heldBack;
        var pending = _outbox.Summary(heldBack); // disk read — kept outside the lock the poll loop takes
        var today = _today.On(DateTime.UtcNow);
        var coverage = _config.DriftNudgesEnabled ? _coverage : null;
        var failingSince = Interlocked.Read(ref _pollFailingSinceTicks);
        var lastPoll = Interlocked.Read(ref _lastPollTicks);
        lock (_lock)
            return new TrackerStatus(IsRunning, _isLocked, pending.Count, _lastSentUtc, _lastSendResult, _lastPollError, _config.PausedUntilUtc,
                today, _lastResolved, coverage, pending.OldestStartUtc, Volatile.Read(ref _rejectedWindows), _lastStatusCode,
                failingSince == 0 ? null : new DateTime(failingSince, DateTimeKind.Utc),
                lastPoll == 0 ? null : new DateTime(lastPoll, DateTimeKind.Utc),
                TimeSpan.FromTicks(Interlocked.Read(ref _unrecordedTicks)),
                _outbox.ExpiredWindows, heldBack.Length);
    }

    // ── Polling ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Credits time from two sources: <b>foreground changes</b>, the moment they happen (<see cref="ForegroundEvents"/>),
    /// and a <b>poll</b> every <see cref="PollInterval"/> for what has no event — idleness, background windows, sound,
    /// the microphone. Each span is credited to what was on screen <em>during</em> it, so a span ends exactly where the
    /// window in front changed.
    /// </summary>
    /// <remarks>
    /// The loop's state lives in a <see cref="PollSession"/> of its own: a settings change restarts the loop, and the
    /// old one may still be finishing a poll while the new one starts.
    /// </remarks>
    private async Task PollLoopAsync(CancellationToken ct)
    {
        var interval = PollInterval;
        var intervalTicks = (long)(interval.TotalSeconds * Stopwatch.Frequency);
        var maxCreditedGap = MaxCreditedGapFor(interval);
        lock (_lock)
        {
            _recorder.MaxCreditedGap = maxCreditedGap;
            _recorder.HoldBack = HoldBackFor(maxCreditedGap);
        }

        var session = new PollSession { CreditedUntil = Stopwatch.GetTimestamp() };

        // The first poll runs at once: there is nothing to credit yet, but it says what is on screen.
        var schedule = new PollSchedule(session.CreditedUntil, intervalTicks);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), schedule.Next);
                if (wait > TimeSpan.Zero) await ForegroundEvents.WaitAsync(wait, ct);
            }
            catch (OperationCanceledException) { break; }

            try
            {
                // Drained on every pass, not only on a wake: a change that arrives as a poll falls due must be credited
                // before the poll, or the poll would credit past it to the window that was in front before.
                if (ForegroundEvents.TryDrain(out var changedAt))
                {
                    // An app rewriting its title many times a second (a terminal, a progress counter) would otherwise
                    // cost a window capture each time. The change keeps its own timestamp, so the spacing costs nothing
                    // in accuracy — only a window in front for less than this goes unseen.
                    var sinceLast = Stopwatch.GetElapsedTime(session.LastChangeHandled);
                    if (sinceLast < MinForegroundChangeSpacing) await Task.Delay(MinForegroundChangeSpacing - sinceLast, ct);

                    OnForegroundChanged(session, changedAt);
                    session.LastChangeHandled = Stopwatch.GetTimestamp();
                }

                // Scheduled before the poll runs, so one that throws waits its interval rather than spinning (PollSchedule).
                var now = Stopwatch.GetTimestamp();
                if (schedule.TakeDue(now))
                {
                    Poll(session, now, maxCreditedGap);

                    // Only a whole poll ends a run of failures: a pass that just handled a window switch says nothing about
                    // whether the screen can be read.
                    Interlocked.Exchange(ref _lastPollTicks, DateTime.UtcNow.Ticks);
                    Interlocked.Exchange(ref _pollFailingSinceTicks, 0);

                    if (session.FailureLog.Recovered(DateTime.UtcNow) is { } ended)
                        _log.Information("Poll recovered after {Failures} failed passes over {Minutes} min",
                            ended.Failures, (int)ended.For.TotalMinutes);
                }

                _lastPollError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // The first failure in full, the same one again as a line every 10 min (PollFailureLog): a poll failing every
                // pass would otherwise write its stack 17,000 times a day.
                var (entry, failures, failingFor) = session.FailureLog.Failed(DateTime.UtcNow, $"{ex.GetType().FullName}: {ex.Message}");
                if (entry == PollLogEntry.Full)
                    _log.Error(ex, "Poll failed");
                else if (entry == PollLogEntry.StillFailing)
                    _log.Error("Poll still failing the same way: {Failures} failed passes over {Minutes} min",
                        failures, (int)failingFor.TotalMinutes);

                _lastPollError = ex.Message;
                Interlocked.CompareExchange(ref _pollFailingSinceTicks, DateTime.UtcNow.Ticks, 0);
            }
        }

        _log.Debug("Poll loop exited");
    }

    /// <summary>One run of the poll loop's own state. Touched by that loop's thread only.</summary>
    private sealed class PollSession
    {
        public ScreenState Screen { get; } = new();

        /// <summary>What a failed pass writes to the log; a run of failures belongs to one loop.</summary>
        public PollFailureLog FailureLog { get; } = new();

        /// <summary>The <see cref="Stopwatch"/> timestamp the recorder has been credited up to.</summary>
        public long CreditedUntil { get; set; }

        /// <summary>When the last foreground change was handled, for <see cref="MinForegroundChangeSpacing"/>.</summary>
        public long LastChangeHandled { get; set; }

        /// <summary>The last poll's sound and microphone, for a foreground change between polls.</summary>
        public ActiveAudioInfo? Audio { get; set; }

        public MicrophoneHolders Microphone { get; set; } = MicrophoneHolders.None;
        public List<int> MicrophonePids { get; set; } = [];
        public DateTime MicrophoneCheckedUtc { get; set; } = DateTime.MinValue;
    }

    /// <summary>
    /// The window in front changed at <paramref name="changedAt"/>. The time up to it goes to what was in front before;
    /// from it, to the new window — unless the user is away, which the next poll settles (it knows about sound).
    /// </summary>
    private void OnForegroundChanged(PollSession session, long changedAt)
    {
        if (_isLocked) return;

        CreditUntil(session, changedAt);
        if (Win32.GetIdleTime().TotalSeconds >= _config.IdleThresholdSeconds) return;

        var hwnd = ForegroundAsCredited();
        var sample = CaptureWindow(hwnd, out var pid, out var process);
        if (sample is null)
        {
            session.Screen.ForegroundChanged(null);
            return;
        }

        var monitors = MonitorHelper.GetMonitors();
        session.Screen.ForegroundChanged(new Observation(sample,
            MonitorHelper.GetWindowMonitorIndex(hwnd, monitors),
            IsBackground: false,
            IsPlayingSound: session.Audio is { } audio && IsPlayingAudio(audio, pid, sample.ExecutablePath),
            IsFullscreen: MonitorHelper.IsWindowFullscreen(hwnd, monitors),
            IsInCall: process is not null && session.Microphone.Holds(process)));
    }

    /// <summary>
    /// The full look at the screen. Credits the span since the last change to what held during it, takes back what was
    /// credited after the last input when this poll is the first to find the user gone, then adopts what it saw.
    /// </summary>
    private void Poll(PollSession session, long now, TimeSpan maxCreditedGap)
    {
        var isLocked = _isLocked;
        var poll = isLocked ? PollResult.Locked : Observe(session);

        CreditUntil(session, now);
        var nowUtc = DateTime.UtcNow;

        var awayFromUtc = session.Screen.Polled(nowUtc, poll);
        if (awayFromUtc is { } awayFrom)
        {
            TimeSpan retracted;
            lock (_lock)
            {
                // Followed on every poll: the idle threshold can change in Settings without a restart.
                _recorder.HoldBack = HoldBackFor(maxCreditedGap);
                retracted = _recorder.Retract(awayFrom);
            }
            _log.Debug("Away — took back {Seconds:0.#}s credited before it was noticed", retracted.TotalSeconds);
        }
        else
        {
            lock (_lock) _recorder.HoldBack = HoldBackFor(maxCreditedGap);
        }

        // Catches its own failures: a nudge going wrong must not show up as a poll error.
        // The instant taken back from is also where an absence began, for the away question. The window and the apps in a call
        // are for the resume (prompt 28).
        _nudges?.OnPoll(nowUtc, maxCreditedGap, isLocked, poll.IsPresent, poll.Foreground, awayFromUtc, poll.ForegroundHandle,
            poll.Observations.Where(o => o.IsInCall).Select(o => o.Sample.ProcessName).ToList());
    }

    /// <summary>Credits the time up to <paramref name="timestamp"/> to what was on screen, and queues the windows that closed.</summary>
    private void CreditUntil(PollSession session, long timestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(session.CreditedUntil, timestamp);
        if (elapsed < TimeSpan.Zero) return;

        var atUtc = DateTime.UtcNow - Stopwatch.GetElapsedTime(timestamp);
        session.CreditedUntil = timestamp;

        Credit(atUtc, elapsed, session.Screen.TakeForSpan());
    }

    /// <summary>Folds one credited span into the recorder and queues the windows it closed. Tests feed it directly.</summary>
    internal void Credit(DateTime atUtc, TimeSpan elapsed, IReadOnlyList<Observation> observations)
    {
        List<ActivityWindow> closed;
        bool credited;
        lock (_lock)
        {
            // Something the user's own rules let through, over a span short enough to be credited: a window should follow.
            credited = observations.Count > 0 && elapsed <= _recorder.MaxCreditedGap;
            closed = _recorder.Record(atUtc, elapsed, observations);
        }
        if (credited) Interlocked.Add(ref _unrecordedTicks, elapsed.Ticks);

        foreach (var window in closed)
        {
            Queue(window);
            _log.Information(
                "Finalized window {WindowStart}: {Count} entries ({Active}s active, {Switches} switches)",
                window.WindowStart, window.Entries.Count, window.Entries.Sum(e => e.ActiveSeconds), window.Entries.Sum(e => e.SwitchCount ?? 0));
        }

        // Sent at once while the server takes them (the tray's "now" wants the newest minute); a loop backing off from a
        // failing server is not woken every minute — that would undo the backoff (SendRetryPolicy).
        if (closed.Count > 0 && !_sendBackingOff) Signal();
    }

    private PollResult Observe(PollSession session)
    {
        var idleTime = Win32.GetIdleTime();
        var idleSeconds = (int)idleTime.TotalSeconds;
        var monitors = MonitorHelper.GetMonitors();
        var audio = AudioSessionHelper.GetActiveAudioInfo();
        var foregroundHwnd = ForegroundAsCredited();
        session.Audio = audio;
        RefreshMicrophone(session);

        // ── Active (foreground) window ────────────────────────────────────────
        var active = CaptureWindow(foregroundHwnd, out var activePid, out var activeProcess);
        var isActivePlayingSound = active is not null && IsPlayingAudio(audio, activePid, active.ExecutablePath);
        var isActiveInCall = activeProcess is not null && session.Microphone.Holds(activeProcess);

        if (idleSeconds >= _config.IdleThresholdSeconds)
        {
            // No input — but a foreground window playing sound is a film, a talk or a call, and the user
            // is still there. That time used to be dropped with every other idle minute.
            return active is not null && IsPassivelyPresent(idleSeconds, isActivePlayingSound, _config.MaxPassiveIdleMinutes)
                ? new PollResult(
                [
                    new Observation(active,
                        MonitorHelper.GetWindowMonitorIndex(foregroundHwnd, monitors),
                        IsBackground: false,
                        IsPlayingSound: true,
                        IsFullscreen: MonitorHelper.IsWindowFullscreen(foregroundHwnd, monitors),
                        IsInCall: isActiveInCall)
                ], IsPresent: true, active, IsPassive: true, IdleTime: idleTime, ForegroundHandle: foregroundHwnd)
                : new PollResult([], IsPresent: false, null, IdleTime: idleTime);
        }

        var observations = new List<Observation>();
        var trackedKeys = new HashSet<string>();

        if (active is not null)
        {
            observations.Add(new Observation(active,
                MonitorHelper.GetWindowMonitorIndex(foregroundHwnd, monitors),
                IsBackground: false,
                IsPlayingSound: isActivePlayingSound,
                IsFullscreen: MonitorHelper.IsWindowFullscreen(foregroundHwnd, monitors),
                IsInCall: isActiveInCall));
            trackedKeys.Add(ScreenState.ProcessKey(active));
        }

        // ── Background windows (other monitors, by visible area) ──────────────
        var backgroundWindows = MonitorHelper.GetBackgroundWindows(
            foregroundHwnd, monitors, _config.MinBackgroundWindowPercent, _config.MaxBackgroundWindowsPerMonitor);

        foreach (var bg in backgroundWindows)
        {
            // Settings left open on the other monitor is no more a window the user went to than one in front.
            if (bg.Pid == OwnPid) continue;

            var sample = ToSample(bg.Process, bg.WindowTitle);
            if (sample is null || !trackedKeys.Add(ScreenState.ProcessKey(sample))) continue;

            observations.Add(new Observation(sample, bg.MonitorIndex,
                IsBackground: true,
                IsPlayingSound: IsPlayingAudio(audio, bg.Pid, sample.ExecutablePath),
                IsFullscreen: false,
                IsInCall: session.Microphone.Holds(bg.Process)));
        }

        // ── Audio-playing processes, then call apps, not yet tracked ──────────
        // A call app is usually behind the window being worked in, often silent (muted, nobody talking), and its flag
        // needs an entry to go on. It is observed like any background window; it is never credited active time it did
        // not have in front.
        foreach (var pid in audio.Pids.Concat(session.MicrophonePids))
        {
            var process = ProcessInfoCache.Get(pid);
            if (process is null) continue;

            var mainWindow = GetMainWindow(pid);
            var sample = ToSample(process, mainWindow != nint.Zero ? Win32.GetWindowTitle(mainWindow) : null);
            if (sample is null || !trackedKeys.Add(ScreenState.ProcessKey(sample))) continue;

            observations.Add(new Observation(sample,
                MonitorHelper.GetWindowMonitorIndex(mainWindow, monitors),
                IsBackground: true,
                IsPlayingSound: IsPlayingAudio(audio, pid, sample.ExecutablePath),
                IsFullscreen: false,
                IsInCall: session.Microphone.Holds(process)));
        }

        return new PollResult(observations, IsPresent: true, active, IdleTime: idleTime,
            ForegroundHandle: active is null ? nint.Zero : foregroundHwnd);
    }

    /// <summary>
    /// Which apps hold the microphone, at most every <see cref="MicrophoneCheckInterval"/>: a registry read, and for a
    /// packaged call app a look at every process's package identity.
    /// </summary>
    private static void RefreshMicrophone(PollSession session)
    {
        var now = DateTime.UtcNow;
        if (now - session.MicrophoneCheckedUtc < MicrophoneCheckInterval) return;

        session.MicrophoneCheckedUtc = now;
        session.Microphone = MicrophoneUsage.GetHolders();
        session.MicrophonePids = session.Microphone.FindProcessIds();
    }

    /// <summary>
    /// Whether an idle user still counts as present: only while the foreground window is audibly playing,
    /// and only up to <paramref name="maxPassiveIdleMinutes"/> without input, so autoplay left running is
    /// not a night of "watching". Fullscreen alone is deliberately not enough — a paused fullscreen video or
    /// game with the user gone looks exactly like one being watched.
    /// </summary>
    internal static bool IsPassivelyPresent(int idleSeconds, bool isForegroundPlayingSound, int maxPassiveIdleMinutes) =>
        isForegroundPlayingSound && idleSeconds < maxPassiveIdleMinutes * 60;

    /// <summary>
    /// The window in front as the tracker credits it: the capture box stands for the window it gives focus back to, and the
    /// tracker's other windows (the tray's menu, Settings, Privacy, sign-in) for the newest real window of another process
    /// before them (<see cref="CaptureFocus.StandIn"/>), so neither is a switch nor time of its own. The box is a tool window,
    /// so it never shows up among the background windows; the others are skipped there (<see cref="OwnPid"/>).
    /// </summary>
    private static nint ForegroundAsCredited() =>
        CaptureFocus.StandIn(Win32.GetForegroundWindow(), CaptureBoxHandles.Box, CaptureBoxHandles.ReturnTo,
            isOwn: hWnd => Win32.GetWindowProcessId(hWnd) == OwnPid,
            before: () => CaptureFocus.PickReturnTarget(ForegroundEvents.RecentForeignForegrounds(), Win32.IsRealWindow));

    /// <summary>
    /// The window "This is…" is about (prompt 29), as it would be uploaded: normalized, then through the local privacy rules —
    /// with a filter of its own, since the poll loop's is not thread-safe and this runs on the UI thread. Null when the handle is
    /// gone or its process can't be read. The raw title goes no further than here.
    /// </summary>
    public WindowInFront? DescribeForMapping(nint hWnd)
    {
        if (hWnd == nint.Zero) return null;
        var process = ProcessInfoCache.GetForWindow(hWnd, out _);
        if (process is null) return null;

        var rawTitle = Win32.GetWindowTitle(hWnd);
        var normalized = WindowTitleNormalizer.Normalize(process.ProcessName, process.ProductName, rawTitle);
        var title = _mappingPrivacy.Apply(_config, process.ProcessName, process.ProductName, rawTitle, normalized);
        return MapWindow.Describe(process.ProcessName, process.ProductName, title);
    }

    /// <summary>
    /// A rule was written from here: the before-upload filter downloads the rules for the next window it sends — the pass starts
    /// now — rather than within 5 minutes. (Rules are only fetched when there is something to send; they matter only then.)
    /// </summary>
    public void RefreshRulesNow()
    {
        _trackerRules.MarkStale();
        RequestSend();
    }

    /// <summary>This process: its windows are the tracker's own, never recorded (review L16).</summary>
    private static readonly int OwnPid = Environment.ProcessId;

    private ActivitySample? CaptureWindow(nint hWnd, out int pid, out ProcessInfo? process)
    {
        pid = 0;
        process = null;
        if (hWnd == nint.Zero) return null;

        process = ProcessInfoCache.GetForWindow(hWnd, out pid);
        if (process is null) return null;

        return ToSample(process, Win32.GetWindowTitle(hWnd));
    }

    /// <summary>
    /// The window as it may be recorded, or null when it may not be — an ignore rule, or a private / hide-title
    /// window under <see cref="PrivateWindowHandling.Drop"/>. The raw title goes no further than this.
    /// </summary>
    private ActivitySample? ToSample(ProcessInfo process, string? rawTitle)
    {
        var normalized = WindowTitleNormalizer.Normalize(process.ProcessName, process.ProductName, rawTitle);
        var title = _privacy.Apply(_config, process.ProcessName, process.ProductName, rawTitle, normalized);
        if (title is null) return null;

        return new ActivitySample
        {
            ProcessName = process.ProcessName,
            WindowTitle = title,
            ExecutablePath = process.ExecutablePath,
            ProductName = process.ProductName
        };
    }

    private static nint GetMainWindow(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainWindowHandle;
        }
        catch { return nint.Zero; }
    }

    private static bool IsPlayingAudio(ActiveAudioInfo audio, int pid, string? exePath) =>
        audio.Pids.Contains(pid) || (exePath is not null && audio.ExePaths.Contains(exePath));

    private static TimeSpan MaxCreditedGapFor(TimeSpan pollInterval) =>
        TimeSpan.FromTicks(Math.Max(pollInterval.Ticks * 3, TimeSpan.FromSeconds(10).Ticks));

    /// <summary>
    /// The longest idle threshold idle backdating takes back in full at <paramref name="pollIntervalMs"/>: the hold-back
    /// is the threshold plus one credited gap, capped at <see cref="MaxHoldBack"/>. 35 s at the default 5 s poll. Settings
    /// says it in the idle hint.
    /// </summary>
    internal static int FullyTakenBackSeconds(int pollIntervalMs)
    {
        var poll = TimeSpan.FromMilliseconds(ConfigLimits.PollIntervalMs.Clamp(pollIntervalMs));
        return Math.Max(0, (int)(MaxHoldBack - MaxCreditedGapFor(poll)).TotalSeconds);
    }

    /// <summary>
    /// How long credited time stays retractable: the idle threshold — the seconds idle backdating takes back — plus one
    /// credited gap, because idleness is noticed up to a poll after the threshold ran out. At most
    /// <see cref="MaxHoldBack"/>, so a longer threshold is backdated only that far.
    /// </summary>
    private TimeSpan HoldBackFor(TimeSpan maxCreditedGap)
    {
        var holdBack = TimeSpan.FromSeconds(Math.Max(0, _config.IdleThresholdSeconds)) + maxCreditedGap;
        return holdBack < MaxHoldBack ? holdBack : MaxHoldBack;
    }

    // ── Sending ──────────────────────────────────────────────────────────────

    private async Task SendLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref _sendPassesStarted);

            // First: a thought is a few bytes, and the user just parked it; it should not wait behind an offline afternoon.
            try
            {
                if (_captureDelivery is not null) await _captureDelivery.TickAsync(DateTime.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Error(ex, "Capture delivery failed");
            }

            try
            {
                await SendPendingAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Error(ex, "Send loop error");
            }

            try
            {
                await KeepAliveWhilePausedAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Error(ex, "Keep-alive failed");
            }

            try
            {
                await RefreshCoverageAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Error(ex, "Mapping coverage refresh failed");
            }

            try
            {
                await _review.TickAsync(DateTime.UtcNow, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.Error(ex, "Evening review failed");
            }

            Interlocked.Increment(ref _sendPassesFinished);

            // 10 s while the server takes what it is sent, longer while nothing gets through (SendRetryPolicy).
            try
            {
                await _sendSignal.WaitAsync(_retry.NextWait(DateTime.UtcNow), ct);
                if (Interlocked.Exchange(ref _wokenOnPurpose, false)) _retry.Woken();
            }
            catch (OperationCanceledException) { break; }
        }

        _log.Debug("Send loop exited");
    }

    /// <summary>
    /// Sends pending windows oldest first. Which window goes next and when the pass ends is
    /// <see cref="SendRetryPolicy"/>'s call: offline or signed out it ends at the first window, since the rest would fail
    /// the same way, each after its own timeout; a window the server keeps failing on (a 5xx) is gone past and held back,
    /// so it can't block the ones behind it.
    /// </summary>
    /// <remarks>
    /// Each window first loses the entries the user's server rules ignore (<see cref="TrackerRules"/>), with rules
    /// fetched at most <see cref="TrackerRulesRefreshInterval"/> ago — a backlog sent after a day offline is
    /// filtered with today's rules, not with the ones it was recorded under. A window nothing is left of is
    /// removed here: a server from before empty heartbeats refuses one, and there is no minute left to store anyway.
    /// </remarks>
    private async Task SendPendingAsync(CancellationToken ct)
    {
        try
        {
            await SendPassAsync(ct);
        }
        finally
        {
            _sendBackingOff = _retry.IsBackingOff(DateTime.UtcNow);
            _heldBack = _retry.HeldBack();
        }
    }

    private async Task SendPassAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!_retry.MaySend(now)) return; // the server's Retry-After isn't over

        var pending = _outbox.Pending(now, WindowsPerSendPass, start => !_retry.IsDue(start, now));
        if (pending.Count == 0)
        {
            _retry.NothingToSend();
            return;
        }

        if (!await RefreshTrackerRulesAsync(ct))
        {
            _retry.CouldNotStart();
            return;
        }

        var toSend = new List<(OutboxItem Item, ActivityWindow Window)>(pending.Count);
        foreach (var item in pending)
        {
            var filtered = _trackerRules.Filter(item.Window);
            if (filtered is null)
            {
                if (_outbox.Remove(item)) TakeBackUnstored(item.Window, null);
                _log.Debug("Window {WindowStart}: every entry is ignored by a server rule — not sent", item.Window.WindowStart);
                continue;
            }
            toSend.Add((item, filtered));
        }
        if (toSend.Count == 0)
        {
            _retry.NothingToSend();
            return;
        }

        var pass = _retry.BeginPass(toSend.Select(s => s.Item.Window.WindowStart).ToList(), now);
        while (pass.Next() is { } index)
        {
            var (item, window) = toSend[index];
            var outcome = await _apiClient.SendActivityWindowAsync(window, ct);
            lock (_lock)
            {
                _lastSendResult = outcome.Result;
                _lastStatusCode = outcome.StatusCode;
            }

            var start = item.Window.WindowStart;
            if (pass.Answered(index, WindowAnswer.From(outcome), DateTime.UtcNow) == SendStep.TryNextFirst)
                _log.Information(_retry.IsHeldBack(start)
                        ? "Window {WindowStart} failed again ({StatusCode}) — held back, tried less often; the others go first"
                        : "Window {WindowStart} failed ({StatusCode}) — trying the others first",
                    start, outcome.StatusCode);

            switch (outcome.Result)
            {
                case SendResult.Sent:
                    // Today's figures count a window once, when it is settled: one rewritten in flight goes again as a
                    // whole, and its first answer covers only part of it.
                    if (_outbox.Remove(item))
                    {
                        TakeBackUnstored(item.Window, window);
                        if (outcome.Response is { } settled) _today.AddResolved(window.WindowStart, settled);
                    }
                    lock (_lock) _lastSentUtc = DateTime.UtcNow;
                    _log.Debug("Sent window {WindowStart} ({Count} entries, {Dropped} ignored by a server rule)",
                        window.WindowStart, window.Entries.Count, item.Window.Entries.Count - window.Entries.Count);
                    if (outcome.Response is { } response)
                        OnResolved(window.WindowStart, response);
                    break;

                case SendResult.Rejected:
                    // Logged with the server's reason by ApiClient. Retrying an identical batch cannot help.
                    if (_outbox.Remove(item))
                    {
                        TakeBackUnstored(item.Window, null);
                        Interlocked.Increment(ref _rejectedWindows); // settled, so counted once: a rewritten window goes again
                    }
                    break;

                default:
                    break; // kept; the pass says whether the others go
            }
        }

        _retry.EndPass(pass);
    }

    /// <summary>
    /// Tells the server a paused tracker is still here (<see cref="PauseKeepAlive"/>). Deliberately beside the send pass, not
    /// in it: no outbox, and no outcome reaches the status, so a refusal is never counted as a lost minute.
    /// </summary>
    private async Task KeepAliveWhilePausedAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        DateTime? lastStored;
        lock (_lock) lastStored = _lastSentUtc;
        if (!_keepAlive.IsDue(IsPaused(now), _apiClient.HasSession, lastStored, now)) return;

        var outcome = await _apiClient.SendActivityWindowAsync(PauseKeepAlive.Window(now), ct);
        _keepAlive.Answered(outcome.Result, now);
        _log.Debug("Keep-alive while paused: {Result}, no minute rides on it", outcome.Result);
    }

    /// <summary>
    /// Takes what never got stored out of today's total: the entries a server rule dropped (<paramref name="sent"/> is
    /// what was left), or all of a window nothing was sent of or the server refused (<paramref name="sent"/> null).
    /// Only once the window is settled — one rewritten in flight goes again as a whole and is settled then.
    /// </summary>
    private void TakeBackUnstored(ActivityWindow queued, ActivityWindow? sent) =>
        _today.Add(queued.WindowStart, (sent?.Entries.Sum(e => e.ActiveSeconds) ?? 0) - queued.Entries.Sum(e => e.ActiveSeconds));

    /// <summary>Today's busiest activities on this PC, for the tray's breakdown.</summary>
    public IReadOnlyList<ActivityTotal> GetTodayTop(int count) => _today.Top(DateTime.UtcNow, count);

    /// <summary>
    /// What the server said about a stored minute: the newest one is the tray's "now", and every one goes to the drift
    /// nudge and the start ramp, which skip a backlog minute themselves.
    /// </summary>
    private void OnResolved(DateTime windowStartUtc, HeartbeatResponse response)
    {
        var minute = new ResolvedMinute(MinuteVerdict.AsUtc(windowStartUtc), response);
        lock (_lock)
            if (_lastResolved is null || minute.WindowStartUtc >= _lastResolved.WindowStartUtc)
                _lastResolved = minute;

        _nudges?.OnMinuteResolved(DateTime.UtcNow, MinuteVerdict.From(windowStartUtc, response), PlanView.From(windowStartUtc, response));
    }

    /// <summary>
    /// Fetches the mapping coverage behind the "map these apps to enable drift nudges" prompt, hourly and only while
    /// drift nudges are on: it is a week of the user's ledger resolved against their rules, not something to ask for
    /// every pass.
    /// </summary>
    private async Task RefreshCoverageAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!_config.DriftNudgesEnabled || _coverageNotSupported || !_apiClient.HasSession) return;
        if (now - _coverageCheckedUtc < CoverageRefreshInterval) return;

        var fetch = await _apiClient.FetchCoverageAsync(ct);
        switch (fetch.Status)
        {
            case CoverageFetch.Fetched:
                _coverage = fetch.Coverage;
                _coverageCheckedUtc = now;
                _log.Information("Mapping coverage: {Uncovered} busy unmapped apps", fetch.Coverage?.Uncovered.Count ?? 0);
                break;
            case CoverageFetch.NotSupported:
                _coverageNotSupported = true;
                _log.Information("The server has no mapping-coverage route — no mapping prompt");
                break;
            default:
                // Try again in a few minutes rather than the full hour.
                _coverageCheckedUtc = now - CoverageRefreshInterval + TimeSpan.FromMinutes(5);
                break;
        }
    }

    /// <summary>
    /// Brings the server rules up to date when they are due. False when nothing is known yet and the download
    /// failed: the pass then waits rather than upload what a rule might cover. A server without the route counts
    /// as known-empty — it still filters on the heartbeat, and waiting for it would hold the outbox for good.
    /// Once a set is held, a failed download keeps using it and tries again on the next pass.
    /// </summary>
    private async Task<bool> RefreshTrackerRulesAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (!_trackerRules.IsDue(now, TrackerRulesRefreshInterval)) return true;

        var fetch = await _apiClient.FetchTrackerRulesAsync(_trackerRules.ETag, ct);
        switch (fetch.Status)
        {
            case TrackerRulesFetch.Updated:
                _trackerRules.Replace(fetch.Rules ?? [], fetch.ETag, now);
                _log.Information("Server rules updated: {Count} active", _trackerRules.Count);
                return true;

            case TrackerRulesFetch.Unchanged:
                _trackerRules.MarkChecked(now);
                return true;

            case TrackerRulesFetch.NotSupported:
                if (!_trackerRules.IsKnown)
                    _log.Information("The server has no rules route — sending unfiltered; it applies its rules on arrival");
                _trackerRules.Replace([], null, now);
                return true;

            default:
                return _trackerRules.IsKnown;
        }
    }

    // ── System events ────────────────────────────────────────────────────────

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
                _log.Information("Session locked — not recording");
                _isLocked = true;
                break;
            case SessionSwitchReason.SessionUnlock:
                _log.Information("Session unlocked");
                _isLocked = false;
                break;
            case SessionSwitchReason.SessionLogoff:
                Flush();
                break;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _log.Information("Suspending — flushing the minute in progress");
            Flush();
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _log.Information("Session ending ({Reason}) — flushing the minute in progress", e.Reason);
        Flush();
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        _apiClient.SignedOut -= _trackerRules.Clear;
        _apiClient.SignedOut -= ForgetServerAnswers;

        // Let an in-flight poll finish before flushing, so nothing it records lands after the flush.
        ForegroundEvents.Uninstall();
        _pollCts?.Cancel();
        try { _pollTask?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        Flush();

        // Longer than a sent refresh is allowed to outlive the cancel: abandoning it loses the rotated pair.
        _lifetimeCts.Cancel();
        try { _sendTask.Wait(ApiClient.ExitGrace + TimeSpan.FromSeconds(2)); } catch (AggregateException) { }

        _pollCts?.Dispose();
        _lifetimeCts.Dispose();
        _sendSignal.Dispose();
    }
}
