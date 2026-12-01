using System.Collections.Concurrent;
using System.Text.Json;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The wiring around the two pure policies: minutes and polls reaching them, a button press reaching the right one,
/// what "Turn off" and "Switch plan" do, the gap between the two families, and the drift state outliving a restart.
/// </summary>
/// <remarks>
/// Nothing here touches the user's machine: the notifier is a recording fake (no Windows registration, no toast), the
/// browser is a list, the config and the drift state live in a temp folder, and the quiet conditions are off so the
/// real full-screen and microphone state can't decide a test.
/// </remarks>
public sealed class NudgeServiceTests : IDisposable
{
    private static readonly PlannedBlock Thesis = new()
    {
        PlannerTaskId = 1,
        ActivityId = 10,
        ActivityName = "Thesis",
        StartsAtUtc = DateTime.UtcNow.AddHours(-3),
        EndsAtUtc = DateTime.UtcNow.AddHours(3)
    };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nudge-service-{Guid.NewGuid():N}");
    private readonly List<NudgeService> _services = [];
    private readonly List<string> _folders = [];
    private readonly ConcurrentQueue<long> _startedBlocks = new(); // filled from the thread pool
    private readonly ConcurrentQueue<long> _skippedBlocks = new(); // filled from the thread pool
    private readonly List<BreakReport> _breakReports = [];
    private readonly List<AwayAnswered> _awayAnswers = [];
    private readonly List<(DateTime From, DateTime To)> _awayReads = [];
    private AwayKnown? _awayKnown; // what the fake server knows about an absence; null: it can't say
    private int _signIns;
    private int _resumes;
    private int _captureBoxes;
    private readonly List<PlannedBlock> _stopNoteBoxes = [];
    private bool _microphone; // the fake microphone: held while true
    private readonly HashSet<nint> _closedWindows = [];
    private readonly List<nint> _broughtBack = [];

    private DateTime _start = DateTime.UtcNow.AddHours(-2);
    private AppConfig _config = null!; // the latest Create()'s
    private readonly TimeZoneInfo _zone = NoonNow();

    [Fact]
    public void ResolvedMinutes_ReachTheDriftPolicy_AndItsNudgeIsShown()
    {
        var (service, notifier, _) = Create();

        OffPlan(service, 10);

        var nudge = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.Drift, nudge.Kind);
        Assert.Equal("Thesis", nudge.Drift!.PlannedName);
    }

    [Fact]
    public void TurnOff_OnADriftToast_TurnsOffDriftNudgesOnly_AndSavesIt()
    {
        var (service, notifier, _) = Create();
        OffPlan(service, 10);

        service.OnActivated(new NudgeActivation(NudgeKind.Drift, notifier.Shown[^1].Id, NudgeResponse.TurnOff));

        Assert.False(_config.DriftNudgesEnabled);
        Assert.True(_config.HyperfocusNudgesEnabled);
        var saved = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_config.FilePath))!;
        Assert.False(saved.DriftNudgesEnabled);
        Assert.True(saved.HyperfocusNudgesEnabled);
    }

    /// <summary>
    /// Review L9: the break timer fires on a thread-pool thread, where an exception ends the process with nothing flushed.
    /// A null list in a hand-edited config makes the chime settings throw; the timer's tick logs it and carries on.
    /// </summary>
    [Fact]
    public void TheBreakTimer_CannotThrow()
    {
        var (service, _, _) = Create();
        _config.TimeChimeChoices = null!;
        Assert.ThrowsAny<Exception>(() => ChimeSettings.From(_config)); // the trigger is real

        var thrown = Record.Exception(() => service.OnBreakTimer(DateTime.UtcNow));

        Assert.Null(thrown);
    }

    [Fact]
    public void TurnOff_OnAHyperfocusToast_LeavesDriftNudgesOn()
    {
        var (service, _, _) = Create();

        service.OnActivated(new NudgeActivation(NudgeKind.Stretch, 1, NudgeResponse.TurnOff));

        Assert.False(_config.HyperfocusNudgesEnabled);
        Assert.True(_config.DriftNudgesEnabled);
    }

    [Fact]
    public void SwitchPlan_OpensTodaysPlannerInTheWebApp()
    {
        var (service, notifier, opened) = Create();
        OffPlan(service, 10);

        service.OnActivated(new NudgeActivation(NudgeKind.Drift, notifier.Shown[^1].Id, NudgeResponse.SwitchPlan));

        Assert.Equal("https://app.test/day-planner", Assert.Single(opened).AbsoluteUri);
    }

    /// <summary>
    /// "Capture a thought" (desktop prompt 08) opens the capture box, opens nothing in the browser, and settles the block like
    /// "Back to it": parking the thought that pulled the user away is getting back, so no second nudge follows in the block.
    /// </summary>
    [Fact]
    public void Capture_OnADriftToast_OpensTheBox_AndSettlesTheBlock()
    {
        var (service, notifier, opened) = Create();
        OffPlan(service, 10);

        service.OnActivated(new NudgeActivation(NudgeKind.Drift, notifier.Shown[^1].Id, NudgeResponse.Capture));
        OffPlan(service, 30);

        Assert.Equal(1, _captureBoxes);
        Assert.Empty(opened);
        Assert.True(_config.DriftNudgesEnabled);
        Assert.Single(notifier.Shown);
    }

    /// <summary>Back on plan, the toast still in the notification centre is out of date and leaves it.</summary>
    [Fact]
    public void BackOnPlan_WithdrawsTheDriftToast()
    {
        var (service, notifier, _) = Create();
        OffPlan(service, 10);

        Minutes(service, 1, onPlan: true);

        Assert.Equal([NudgeKind.Drift], notifier.Removed);
    }

    /// <summary>"At most one per block" holds across a restart in the middle of the block.</summary>
    [Fact]
    public void ARestart_RemembersTheNudgeAlreadyGivenInTheBlock()
    {
        var (first, firstNotifier, _) = Create();
        OffPlan(first, 10);
        Assert.Single(firstNotifier.Shown);
        first.Dispose();

        var (second, secondNotifier, _) = Create();
        OffPlan(second, 30);

        Assert.Empty(secondNotifier.Shown);
    }

    [Fact]
    public void ARestart_KeepsTheStreak()
    {
        var (first, firstNotifier, _) = Create();
        OffPlan(first, 6);
        first.Dispose();

        var (second, secondNotifier, _) = Create();
        OffPlan(second, 4);

        Assert.Empty(firstNotifier.Shown);
        Assert.Equal(TimeSpan.FromMinutes(10), Assert.Single(secondNotifier.Shown).Length);
    }

    /// <summary>
    /// A drift nudge due right after a hyperfocus one waits out the gap between the families instead of landing a
    /// minute after it — and then still comes.
    /// </summary>
    [Fact]
    public void ADriftNudge_WaitsTenMinutesAfterAHyperfocusOne()
    {
        var (service, notifier, _) = Create();
        var t0 = _start;
        var app = new ActivitySample { ProcessName = "chrome", WindowTitle = "YouTube", ProductName = "Google Chrome" };

        // At the computer for 90 minutes: the stretch nudge at t0 + 90 min.
        for (var poll = t0; poll <= t0.AddMinutes(90); poll = poll.AddSeconds(10))
            service.OnPoll(poll, TimeSpan.FromSeconds(30), isLocked: false, isPresent: true, app);
        Assert.Equal(NudgeKind.Stretch, Assert.Single(notifier.Shown).Kind);

        // Off plan from t0 + 81 min: due at the 10th minute (answered at t0 + 91 min), held until t0 + 100 min.
        _start = t0.AddMinutes(81);
        OffPlan(service, 18);
        Assert.Single(notifier.Shown);

        OffPlan(service, 1);
        var drift = notifier.Shown[^1];
        Assert.Equal(NudgeKind.Drift, drift.Kind);
        Assert.Equal(TimeSpan.FromMinutes(19), drift.Length);
    }

    // ---- the break handed to the phone (prompt 10) --------------------------

    /// <summary>
    /// "Taking a break" is reported with the timer's end, and coming back to the desk before it reports the end — no
    /// break-over toast, so the desk says nothing the phone might say too.
    /// </summary>
    [Fact]
    public void TakingABreak_IsReported_AndTheReturnToTheDeskEndsIt()
    {
        var (service, notifier, _) = Create();
        var now = DateTime.UtcNow; // a press is answered on the real clock
        var app = new ActivitySample { ProcessName = "rider", WindowTitle = "Thesis", ProductName = "Rider" };
        for (var poll = now.AddMinutes(-91); poll <= now; poll = poll.AddSeconds(10))
            service.OnPoll(poll, TimeSpan.FromSeconds(30), isLocked: false, isPresent: true, app);
        var stretch = Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.Stretch, stretch.Id, NudgeResponse.TakeBreak));

        var started = Assert.Single(_breakReports);
        Assert.Null(started.EndedUtc);
        Assert.Equal(TimeSpan.FromMinutes(_config.BreakTimerMinutes), started.PlannedEndUtc - started.StartedUtc);

        service.OnPoll(now.AddMinutes(2), TimeSpan.FromSeconds(30), isLocked: false, isPresent: false, null);
        service.OnPoll(now.AddMinutes(3), TimeSpan.FromMinutes(2), isLocked: false, isPresent: true, app);

        Assert.Equal(started with { EndedUtc = now.AddMinutes(3) }, _breakReports[^1]);
        Assert.DoesNotContain(notifier.Shown, n => n.Kind == NudgeKind.BreakOver);
    }

    // ---- the start ramp ---------------------------------------------------

    /// <summary>
    /// The heartbeat's answer names the next block; at its start, with someone at the computer, the ramp's toast shows —
    /// and Start now both starts the block on the server and opens its timer in the web app.
    /// </summary>
    [Fact]
    public void TheStartRamp_ShowsAtTheBlocksStart_AndStartNow_StartsItAndOpensItsTimer()
    {
        var (service, notifier, opened) = Create();
        var startsUtc = NextMinute().AddMinutes(1);
        var email = Block(7, "Email", startsUtc, 30);

        Present(service, startsUtc.AddMinutes(-1));
        service.OnMinuteResolved(startsUtc.AddSeconds(-15), Verdict(startsUtc.AddMinutes(-2), null, null),
            new PlanView(startsUtc.AddMinutes(-2), [], email, false, null));
        Assert.Empty(notifier.Shown);

        Present(service, startsUtc);
        var ramp = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.StartRamp, ramp.Kind);
        Assert.Equal("Email", ramp.StartRamp!.PlannedName);

        service.OnActivated(new NudgeActivation(NudgeKind.StartRamp, ramp.Id, NudgeResponse.StartNow));

        Assert.Equal("https://app.test/?track=7", Assert.Single(opened).AbsoluteUri);
        Assert.True(SpinWait.SpinUntil(() => !_startedBlocks.IsEmpty, TimeSpan.FromSeconds(5)), "the block is started on the server");
        Assert.Equal(new[] { 7L }, _startedBlocks);
    }

    /// <summary>
    /// "Not this one" ends drift nudges in that block too: twenty-five minutes off plan in it — past the gap between the
    /// families — and no drift toast. On the server it skips the block, and starts nothing.
    /// </summary>
    [Fact]
    public void NotThisOne_OnTheRamp_AlsoQuietsDriftInThatBlock()
    {
        // Near the real clock: a press is handled at DateTime.UtcNow, and a poll two hours earlier would read as a
        // two-hour stretch to the hyperfocus policy.
        _start = NextMinute().AddMinutes(-2);
        var (service, notifier, opened) = Create();
        Present(service, _start.AddSeconds(30));
        Minutes(service, 1, onPlan: false, withPlan: true);
        var ramp = Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.StartRamp, ramp.Id, NudgeResponse.NotThisOne));
        OffPlan(service, 25);

        Assert.Equal([NudgeKind.StartRamp], notifier.Shown.Select(n => n.Kind));
        Assert.Empty(opened);
        Assert.Empty(_startedBlocks);
        Assert.True(SpinWait.SpinUntil(() => !_skippedBlocks.IsEmpty, TimeSpan.FromSeconds(5)), "the block is skipped on the server");
        Assert.Equal(new[] { ramp.StartRamp!.PlannerTaskId }, _skippedBlocks);
    }

    /// <summary>"In 2 minutes" is still a maybe, and a second press on an answered toast is not current: neither skips.</summary>
    [Fact]
    public void OnlyACurrentNotThisOne_SkipsTheBlock()
    {
        _start = NextMinute().AddMinutes(-2);
        var (service, notifier, _) = Create();
        Present(service, _start.AddSeconds(30));
        Minutes(service, 1, onPlan: false, withPlan: true);
        var ramp = Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.StartRamp, ramp.Id, NudgeResponse.Later));
        service.OnActivated(new NudgeActivation(NudgeKind.StartRamp, ramp.Id, NudgeResponse.NotThisOne));

        Assert.False(SpinWait.SpinUntil(() => !_skippedBlocks.IsEmpty, TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>The test toast's block is not a planner task: nothing reaches the server for it, whichever button.</summary>
    [Theory]
    [InlineData(NudgeResponse.StartNow)]
    [InlineData(NudgeResponse.NotThisOne)]
    public void TheTestToast_TellsTheServerNothing(NudgeResponse response)
    {
        var (service, notifier, _) = Create();
        service.ShowTest(NudgeKind.StartRamp);
        var ramp = Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.StartRamp, ramp.Id, response));

        Assert.False(SpinWait.SpinUntil(() => !_startedBlocks.IsEmpty || !_skippedBlocks.IsEmpty, TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>The ramp's state is kept beside drift.json, so a restart in the block doesn't offer it again.</summary>
    [Fact]
    public void ARestart_DoesNotOfferTheSameBlockAgain()
    {
        var (first, firstNotifier, _) = Create();
        Present(first, _start.AddSeconds(30));
        Minutes(first, 1, onPlan: false, withPlan: true);
        Assert.Equal(NudgeKind.StartRamp, Assert.Single(firstNotifier.Shown).Kind);
        first.Dispose();

        var (second, secondNotifier, _) = Create();
        Present(second, _start.AddSeconds(30));
        Minutes(second, 1, onPlan: false, withPlan: true);

        Assert.Empty(secondNotifier.Shown);
        Assert.True(File.Exists(Path.Combine(_dir, "start-ramp.json")));
    }

    [Fact]
    public void TheStartRamp_Off_ShowsNothing()
    {
        var (service, notifier, _) = Create();
        _config.StartRampEnabled = false;
        Present(service, _start.AddSeconds(30));

        Minutes(service, 1, onPlan: false, withPlan: true);

        Assert.Empty(notifier.Shown);
    }

    // ---- block-end heads-up -----------------------------------------------

    /// <summary>
    /// Five minutes before the end of a block in progress, the heads-up names the next block, and its state is kept beside
    /// drift.json. The next block's ramp then doesn't ask at its start; three minutes in, not moved on, it does.
    /// </summary>
    [Fact]
    public void TheBlockEndHeadsUp_ShowsFiveMinutesBefore_AndTheNextRampWaits()
    {
        var (service, notifier, _) = Create();
        var endsUtc = NextMinute().AddMinutes(10);
        var thesis = Block(5, "Thesis", endsUtc.AddMinutes(-45), 45) with { InProgress = true };
        var email = Block(6, "Email", endsUtc, 30);

        service.OnMinuteResolved(endsUtc.AddMinutes(-5).AddSeconds(-15), Verdict(endsUtc.AddMinutes(-7), null, null),
            new PlanView(endsUtc.AddMinutes(-7), [thesis], email, false, null));
        Present(service, endsUtc.AddMinutes(-5));

        var headsUp = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.BlockEnd, headsUp.Kind);
        Assert.Equal(("Thesis", "Email"), (headsUp.BlockEnd!.PlannedName, headsUp.BlockEnd.NextName));
        Assert.True(File.Exists(Path.Combine(_dir, "block-end.json")));
        service.OnActivated(new NudgeActivation(NudgeKind.BlockEnd, headsUp.Id, NudgeResponse.Dismiss));

        service.OnMinuteResolved(endsUtc.AddSeconds(-15), Verdict(endsUtc.AddMinutes(-2), null, null),
            new PlanView(endsUtc.AddMinutes(-2), [thesis], email, false, null));
        Present(service, endsUtc);
        Assert.Equal([NudgeKind.BlockEnd], notifier.Shown.Select(n => n.Kind));

        service.OnMinuteResolved(endsUtc.AddMinutes(2), Verdict(endsUtc, null, null),
            new PlanView(endsUtc, [email], null, false, null));
        Present(service, endsUtc.AddMinutes(3));

        Assert.Equal([NudgeKind.BlockEnd, NudgeKind.StartRamp], notifier.Shown.Select(n => n.Kind));
        Assert.Equal((6L, TimeSpan.FromMinutes(3)), (notifier.Shown[1].StartRamp!.PlannerTaskId, notifier.Shown[1].StartRamp!.LateBy));
    }

    /// <summary>
    /// Prompt 27: "Note where I stopped" opens the box for the block ending — with the note it carried — and nothing is opened
    /// for OK. The note itself is the box's to queue.
    /// </summary>
    [Fact]
    public void TheBlockEndHeadsUp_NoteWhereIStopped_OpensTheBoxForTheBlockEnding()
    {
        var (service, notifier, _) = Create();
        var endsUtc = NextMinute().AddMinutes(10);
        var thesis = Block(5, "Thesis", endsUtc.AddMinutes(-45), 45) with { InProgress = true, LastStopNote = "section 3.1" };

        service.OnMinuteResolved(endsUtc.AddMinutes(-5).AddSeconds(-15), Verdict(endsUtc.AddMinutes(-7), null, null),
            new PlanView(endsUtc.AddMinutes(-7), [thesis], null, false, null));
        Present(service, endsUtc.AddMinutes(-5));
        var headsUp = Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.BlockEnd, headsUp.Id, NudgeResponse.Dismiss));
        Assert.Empty(_stopNoteBoxes);

        service.OnActivated(new NudgeActivation(NudgeKind.BlockEnd, headsUp.Id, NudgeResponse.NoteStop));
        var box = Assert.Single(_stopNoteBoxes);
        Assert.Equal((5L, "section 3.1"), (box.PlannerTaskId, box.LastStopNote));
    }

    [Fact]
    public void TheBlockEndHeadsUp_Off_ShowsNothing()
    {
        var (service, notifier, _) = Create();
        _config.BlockEndEnabled = false;
        var endsUtc = NextMinute().AddMinutes(10);
        var thesis = Block(5, "Thesis", endsUtc.AddMinutes(-45), 45) with { InProgress = true };

        service.OnMinuteResolved(endsUtc.AddMinutes(-5).AddSeconds(-15), Verdict(endsUtc.AddMinutes(-7), null, null),
            new PlanView(endsUtc.AddMinutes(-7), [thesis], null, false, null));
        Present(service, endsUtc.AddMinutes(-5));

        Assert.Empty(notifier.Shown);
    }

    // ---- upload notices ---------------------------------------------------

    /// <summary>A stall reaches the notifier as a notice of its own kind, once, and leaves when the outbox drains.</summary>
    [Fact]
    public void AStall_IsShownOnce_AndWithdrawnWhenItResolves()
    {
        var (service, notifier, _) = Create();
        var firstSeen = DateTime.UtcNow;
        var now = firstSeen + UploadHealthPolicy.StallGrace;

        service.OnUploadStatus(firstSeen, Stalled(firstSeen));
        Assert.Empty(notifier.Shown);

        service.OnUploadStatus(now, Stalled(now));
        service.OnUploadStatus(now.AddSeconds(2), Stalled(now.AddSeconds(2)));

        var shown = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.UploadHealth, shown.Kind);
        Assert.Equal(UploadProblem.Stalled, shown.Upload!.Problem);

        service.OnUploadStatus(now.AddMinutes(1), new UploadSnapshot(true, false, 0, null, 0));

        Assert.Equal([NudgeKind.UploadHealth], notifier.Removed);
    }

    /// <summary>
    /// "Turn off" on an upload notice is its own switch: the nudges stay on, and what follows is silence. And the other
    /// way round — a nudge's "Turn off" must not silence the notice that tells you the tracker has stopped delivering.
    /// </summary>
    [Fact]
    public void TurnOff_OnAnUploadNotice_SwitchesOffOnlyThose_AndSavesIt()
    {
        var (service, notifier, _) = Create();
        var now = DateTime.UtcNow;
        service.OnUploadStatus(now, Stalled(now));
        service.OnUploadStatus(now + UploadHealthPolicy.StallGrace, Stalled(now + UploadHealthPolicy.StallGrace));
        Assert.Single(notifier.Shown);

        service.OnActivated(new NudgeActivation(NudgeKind.UploadHealth, 1, NudgeResponse.TurnOff));

        Assert.False(_config.UploadNoticesEnabled);
        Assert.True(_config.HyperfocusNudgesEnabled);
        Assert.True(_config.DriftNudgesEnabled);
        Assert.False(JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_config.FilePath))!.UploadNoticesEnabled);
        Assert.Contains(NudgeKind.UploadHealth, notifier.Removed);

        notifier.Shown.Clear();
        service.OnUploadStatus(now.AddDays(3), Stalled(now.AddDays(3)));
        Assert.Empty(notifier.Shown);
    }

    [Fact]
    public void TurnOff_OnANudge_LeavesUploadNoticesOn()
    {
        var (service, _, _) = Create();

        service.OnActivated(new NudgeActivation(NudgeKind.Stretch, 1, NudgeResponse.TurnOff));
        service.OnActivated(new NudgeActivation(NudgeKind.Drift, 1, NudgeResponse.TurnOff));

        Assert.True(_config.UploadNoticesEnabled);
    }

    [Fact]
    public void TheButtons_OpenTheSignInForm_AndTheLogFolder()
    {
        var (service, _, _) = Create();

        service.OnActivated(new NudgeActivation(NudgeKind.UploadHealth, 1, NudgeResponse.SignIn));
        service.OnActivated(new NudgeActivation(NudgeKind.UploadHealth, 1, NudgeResponse.OpenLogs));

        Assert.Equal(1, _signIns);
        Assert.Equal(Program.LogDirectory, Assert.Single(_folders));
    }

    // ---- the pause reminder -----------------------------------------------

    /// <summary>
    /// Fed from the tray's timer, not the poll loop: a pause "until I resume" three hours old is said once, as its own kind,
    /// and leaves when tracking resumes. The nudges' quiet conditions and switches have no say.
    /// </summary>
    [Fact]
    public void AnOldIndefinitePause_IsRemindedAbout_AndTheReminderLeavesOnResume()
    {
        var (service, notifier, _) = Create();
        _config.HyperfocusNudgesEnabled = false;
        _config.DriftNudgesEnabled = false;
        var since = DateTime.UtcNow.AddHours(-3);
        var paused = new PauseSnapshot(DateTime.MaxValue, since, TimeSpan.FromSeconds(3));

        service.OnPauseStatus(DateTime.UtcNow, paused);
        service.OnPauseStatus(DateTime.UtcNow.AddSeconds(2), paused);

        var reminder = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.PauseReminder, reminder.Kind);
        Assert.InRange(reminder.Length, TimeSpan.FromHours(3), TimeSpan.FromHours(3.01));

        service.OnPauseStatus(DateTime.UtcNow.AddMinutes(1), new PauseSnapshot(null, null, TimeSpan.Zero));
        Assert.Equal([NudgeKind.PauseReminder], notifier.Removed);
    }

    [Fact]
    public void PauseReminders_SwitchedOff_SayNothing()
    {
        var (service, notifier, _) = Create();
        _config.PauseRemindersEnabled = false;

        service.OnPauseStatus(DateTime.UtcNow, new PauseSnapshot(DateTime.MaxValue, DateTime.UtcNow.AddDays(-2), TimeSpan.Zero));

        Assert.Empty(notifier.Shown);
    }

    /// <summary>Resume asks the tray to resume; Keep paused doesn't. Both close the toast, and neither touches another switch.</summary>
    [Theory]
    [InlineData(NudgeResponse.Resume, 1)]
    [InlineData(NudgeResponse.KeepPaused, 0)]
    public void ThePauseReminderButtons_ResumeOrNot_AndCloseIt(NudgeResponse response, int resumes)
    {
        var (service, notifier, _) = Create();

        service.OnActivated(new NudgeActivation(NudgeKind.PauseReminder, 1, response));

        Assert.Equal(resumes, _resumes);
        Assert.Equal([NudgeKind.PauseReminder], notifier.Removed);
        Assert.True(_config.PauseRemindersEnabled);
        Assert.True(_config.UploadNoticesEnabled);
    }

    /// <summary>
    /// The chime is fed the server's resolution with the drift verdict, outside any planned block. "Stop for today" removes
    /// it, is saved, and holds after a restart; nothing else is switched off.
    /// </summary>
    [Fact]
    public void TimeChime_ComesFromResolvedMinutes_AndStopForToday_OutlivesARestart()
    {
        var (service, notifier, _) = Create();
        _config.TimeChimeEnabled = true;
        _config.TimeChimeChoices = [new ChimeChoice("activity:7", "YouTube", true)];

        YouTubeMinutes(service, 15);

        var chime = Assert.Single(notifier.Shown);
        Assert.Equal((NudgeKind.TimeChime, "YouTube", TimeSpan.FromMinutes(15)), (chime.Kind, chime.AppName, chime.Length));

        service.OnActivated(new NudgeActivation(NudgeKind.TimeChime, chime.Id, NudgeResponse.StopForToday));
        Assert.Contains(NudgeKind.TimeChime, notifier.Removed);
        Assert.True(_config.TimeChimeEnabled);
        Assert.True(File.Exists(Path.Combine(_dir, "time-chime.json")));

        var (restarted, restartedNotifier, _) = Create();
        _config.TimeChimeEnabled = true;
        _config.TimeChimeChoices = [new ChimeChoice("activity:7", "YouTube", true)];
        YouTubeMinutes(restarted, 15);
        Assert.Empty(restartedNotifier.Shown);
    }

    // ---- recording health (prompt 25) ---------------------------------------

    /// <summary>
    /// Fed by the tray's timer, never the poll loop: a failing poll is said, ignores the quiet conditions (it is the record at
    /// risk), and the notice's "Turn off" is the upload notices' switch — which takes the upload toast away too.
    /// </summary>
    [Fact]
    public void ARecordingProblem_IsSaid_EvenWhenQuiet_AndTurnOffIsTheUploadNoticesSwitch()
    {
        var (service, notifier, _) = Create();
        _config.NudgesQuietUntilUtc = DateTime.MaxValue;
        var since = DateTime.UtcNow;
        var now = since + RecordingHealthPolicy.FailingAfter;

        service.OnRecordingStatus(now, new RecordingSnapshot(true, false, false, TimeSpan.FromSeconds(2), since, since, TimeSpan.Zero));

        var shown = Assert.Single(notifier.Shown);
        Assert.Equal((NudgeKind.RecordingHealth, RecordingProblem.PollFailing), (shown.Kind, shown.Recording!.Problem));

        service.OnActivated(new NudgeActivation(NudgeKind.RecordingHealth, shown.Id, NudgeResponse.OpenLogs));
        Assert.Single(_folders);

        service.OnActivated(new NudgeActivation(NudgeKind.RecordingHealth, shown.Id, NudgeResponse.TurnOff));
        Assert.False(_config.UploadNoticesEnabled);
        Assert.True(_config.HyperfocusNudgesEnabled);
        Assert.Contains(NudgeKind.RecordingHealth, notifier.Removed);
        Assert.Contains(NudgeKind.UploadHealth, notifier.Removed);
    }

    // ---- "Quiet nudges for…" (prompt 25) ------------------------------------

    /// <summary>A drift nudge due while quiet is held, not dropped: it shows once the quiet ends, while it is still true.</summary>
    [Fact]
    public void QuietNudges_HoldADueDriftNudge_UntilTheyAreTurnedBackOn()
    {
        var (service, notifier, _) = Create();
        _config.NudgesQuietUntilUtc = DateTime.MaxValue;

        OffPlan(service, 15);
        Assert.Empty(notifier.Shown);

        _config.NudgesQuietUntilUtc = null; // "Turn nudges back on"
        OffPlan(service, 1);

        Assert.Equal(NudgeKind.Drift, Assert.Single(notifier.Shown).Kind);
    }

    /// <summary>A timed quiet ends by itself: the first minute after its end shows the held nudge.</summary>
    [Fact]
    public void QuietNudges_ForAWhile_EndByThemselves()
    {
        var (service, notifier, _) = Create();
        // Each minute is answered 65 s after it began: the 12th's answer is still quiet, the 13th's is not.
        _config.NudgesQuietUntilUtc = _start.AddMinutes(13);

        OffPlan(service, 12);
        Assert.Empty(notifier.Shown);

        OffPlan(service, 2);
        Assert.Equal(NudgeKind.Drift, Assert.Single(notifier.Shown).Kind);
    }

    /// <summary>A chime mark is a moment, not a state: one passed in quiet is skipped, and the next mark still comes.</summary>
    [Fact]
    public void QuietNudges_SkipAChimeMark_AndTheNextOneComes()
    {
        var (service, notifier, _) = Create();
        _config.TimeChimeEnabled = true;
        _config.TimeChimeChoices = [new ChimeChoice("activity:7", "YouTube", true)];
        _config.NudgesQuietUntilUtc = DateTime.MaxValue;

        YouTubeMinutes(service, 15);
        Assert.Empty(notifier.Shown);

        _config.NudgesQuietUntilUtc = null;
        YouTubeMinutes(service, 1);
        Assert.Empty(notifier.Shown); // the 15-minute mark is not said late

        YouTubeMinutes(service, 14);
        var chime = Assert.Single(notifier.Shown);
        Assert.Equal(TimeSpan.FromMinutes(30), chime.Length);
    }

    /// <summary>The record at risk is never quiet: the upload notice and the "still paused" reminder ignore it.</summary>
    [Fact]
    public void QuietNudges_LeaveTheUploadNotice_AndThePauseReminder()
    {
        var (service, notifier, _) = Create();
        _config.NudgesQuietUntilUtc = DateTime.MaxValue;
        var now = DateTime.UtcNow;

        service.OnUploadStatus(now, Stalled(now));
        service.OnUploadStatus(now + UploadHealthPolicy.StallGrace, Stalled(now + UploadHealthPolicy.StallGrace));
        var paused = new PauseSnapshot(DateTime.MaxValue, now.AddHours(-3), TimeSpan.FromSeconds(3));
        service.OnPauseStatus(now, paused);
        service.OnPauseStatus(now.AddSeconds(2), paused);

        Assert.Equal([NudgeKind.UploadHealth, NudgeKind.PauseReminder], notifier.Shown.Select(n => n.Kind));
    }

    [Fact]
    public void TimeChime_IsQuietInsideAPlannedBlock_WhileDriftNudgesAreOn()
    {
        var (service, notifier, _) = Create();
        _config.TimeChimeEnabled = true;
        _config.TimeChimeChoices = [new ChimeChoice("activity:7", "YouTube", true)];

        YouTubeMinutes(service, 15, Thesis);

        Assert.DoesNotContain(notifier.Shown, n => n.Kind == NudgeKind.TimeChime);
    }

    /// <summary>
    /// Prompt 23 end to end: the poll loop's polls and its "away from" instant reach the policy, the return shows the question
    /// with the chosen answer, and pressing it hands the absence and the activity to the reporter.
    /// </summary>
    [Fact]
    public async Task AnAbsence_IsAskedAboutOnReturn_AndTheAnswerIsReported()
    {
        var (service, notifier, _) = Create();
        _config.AwayAnswers = [new AwayChoice(21, "Rest")];
        var left = DateTime.UtcNow.AddHours(-1);

        await AwayFor(service, left, minutes: 47);

        var question = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.AwayReturn, question.Kind);
        Assert.Equal((left, left.AddMinutes(47)), (question.Away!.FromUtc, question.Away.ToUtc));
        Assert.Equal([new AwayAnswer(21, "Rest", false)], question.Away.Answers);

        service.OnActivated(new NudgeActivation(NudgeKind.AwayReturn, question.Id, NudgeResponse.AwayAnswer, 0));

        Assert.Equal([new AwayAnswered(left, left.AddMinutes(47), 21)], _awayAnswers);
    }

    /// <summary>"Something else" opens the web app's manual log with the absence filled in, and sends nothing.</summary>
    [Fact]
    public async Task SomethingElse_OpensTheManualLog_PreFilled()
    {
        var (service, notifier, opened) = Create();
        var left = new DateTime(DateTime.UtcNow.AddHours(-1).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

        await AwayFor(service, left, minutes: 30);
        service.OnActivated(new NudgeActivation(NudgeKind.AwayReturn, Assert.Single(notifier.Shown).Id, NudgeResponse.SomethingElse));

        var uri = Assert.Single(opened);
        Assert.Equal("https://app.test" + NudgeService.ManualLogPath(left, left.AddMinutes(30)), uri.ToString());
        Assert.Contains($"start={left:yyyy-MM-dd'T'HH:mm:ss'Z'}", uri.Query);
        Assert.Empty(_awayAnswers);
    }

    /// <summary>The tray's pause status reaches the policy: an absence a pause fell into is not asked about.</summary>
    [Fact]
    public void AnAbsenceWithAPauseInIt_IsNotAsked()
    {
        var (service, notifier, _) = Create();
        var left = DateTime.UtcNow.AddHours(-1);
        Present(service, left);
        service.OnPoll(left.AddMinutes(1), TimeSpan.FromMinutes(2), isLocked: false, isPresent: false, null, awayFromUtc: left);

        service.OnPauseStatus(left.AddMinutes(2), new PauseSnapshot(DateTime.MaxValue, left.AddMinutes(2), TimeSpan.FromMinutes(2)));
        Present(service, left.AddMinutes(40));

        Assert.DoesNotContain(notifier.Shown, n => n.Kind == NudgeKind.AwayReturn);
    }

    /// <summary>
    /// The server's account reaches the toast (prompt 23 follow-up): asked with the absence's span, its phone time rides on
    /// the toast, and an absence History already mostly holds is not asked about at all.
    /// </summary>
    [Fact]
    public async Task WhatTheServerKnows_IsAskedForTheSpan_AndAMostlyRecordedAbsenceIsNotAskedAbout()
    {
        var (service, notifier, _) = Create();
        var left = DateTime.UtcNow.AddHours(-3);
        _awayKnown = new AwayKnown { PhoneSeconds = 1200, PhoneApps = [new AwayPhoneApp("YouTube", 900)] };

        await AwayFor(service, left, minutes: 47);

        Assert.Equal([(left, left.AddMinutes(47))], _awayReads);
        Assert.Equal(1200, Assert.Single(notifier.Shown).Away!.Known!.PhoneSeconds);

        _awayKnown = new AwayKnown { RecordedSeconds = 40 * 60 };
        await AwayFor(service, left.AddMinutes(60), minutes: 47);

        Assert.Single(notifier.Shown);
    }

    // ---- back to what you were doing (prompt 28) ---------------------------

    private const nint ThesisWindow = 101;
    private static readonly ActivitySample ThesisDoc = new() { ProcessName = "WINWORD", WindowTitle = "thesis.docx", ProductName = "Word" };
    private static readonly ActivitySample TeamsChat = new() { ProcessName = "ms-teams", WindowTitle = "Chat", ProductName = "Microsoft Teams" };

    /// <summary>
    /// The poll loop's window and the microphone reach the policy: at the end of a call, the window worked in before it is named,
    /// and Back to it brings that window — checked open again first — to the front.
    /// </summary>
    [Fact]
    public void AtTheEndOfACall_TheWindowBeforeItIsOffered_AndBackToItBringsIt()
    {
        var (service, notifier, _) = Create();
        var t = DateTime.UtcNow.AddMinutes(-30);
        t = InFront(service, t, ThesisDoc, ThesisWindow, 15);

        _microphone = true;
        t = InFront(service, t, TeamsChat, 303, 12, callApps: ["ms-teams"]);
        _microphone = false;
        InFront(service, t, TeamsChat, 303, 1);

        var shown = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.Resume, shown.Kind);
        Assert.Equal((ResumeTrigger.Call, ThesisWindow, TimeSpan.FromMinutes(15)), (shown.Resume!.Trigger, shown.Resume.Window.Handle, shown.Resume.Stay));

        service.OnActivated(new NudgeActivation(NudgeKind.Resume, shown.Id, NudgeResponse.BackToIt));

        Assert.Equal([ThesisWindow], _broughtBack);
    }

    /// <summary>A window closed between the toast and the press is not raised — its handle may be another window's by then.</summary>
    [Fact]
    public void BackToIt_OnAWindowClosedSince_BringsNothing()
    {
        var (service, notifier, _) = Create();
        var t = DateTime.UtcNow.AddMinutes(-30);
        t = InFront(service, t, ThesisDoc, ThesisWindow, 15);
        _microphone = true;
        t = InFront(service, t, TeamsChat, 303, 12, callApps: ["ms-teams"]);
        _microphone = false;
        InFront(service, t, TeamsChat, 303, 1);

        _closedWindows.Add(ThesisWindow);
        service.OnActivated(new NudgeActivation(NudgeKind.Resume, Assert.Single(notifier.Shown).Id, NudgeResponse.BackToIt));

        Assert.Empty(_broughtBack);
    }

    /// <summary>
    /// After an absence the away question asks about, one toast: the window rides on the question, and its "Open …" brings
    /// the window back and answers nothing.
    /// </summary>
    [Fact]
    public async Task AfterAnAbsence_TheWindowRidesOnTheAwayQuestion()
    {
        var (service, notifier, _) = Create();
        var left = DateTime.UtcNow.AddMinutes(-40);
        await AwayFrom(service, InFront(service, left.AddMinutes(-20), ThesisDoc, ThesisWindow, 20), minutes: 35);

        var away = Assert.Single(notifier.Shown);
        Assert.Equal(NudgeKind.AwayReturn, away.Kind);
        Assert.Equal(ThesisWindow, away.Away!.Resume!.Window.Handle);

        service.OnActivated(new NudgeActivation(NudgeKind.AwayReturn, away.Id, NudgeResponse.BackToIt));

        Assert.Equal([ThesisWindow], _broughtBack);
        Assert.Empty(_awayAnswers);
    }

    /// <summary>The server already held the absence, so the question is settled without a toast: the window gets its own.</summary>
    [Fact]
    public async Task AfterAnAbsenceTheServerAlreadyHolds_TheWindowGetsItsOwnToast()
    {
        var (service, notifier, _) = Create();
        _awayKnown = new AwayKnown { RecordedSeconds = 35 * 60 };
        var left = DateTime.UtcNow.AddMinutes(-40);

        await AwayFrom(service, InFront(service, left.AddMinutes(-20), ThesisDoc, ThesisWindow, 20), minutes: 35);

        var shown = Assert.Single(notifier.Shown);
        Assert.Equal((NudgeKind.Resume, ResumeTrigger.Away), (shown.Kind, shown.Resume!.Trigger));
    }

    [Fact]
    public void TurnOff_OnAResume_TurnsOffOnlyIt_AndSavesIt()
    {
        var (service, notifier, _) = Create();
        service.ShowTest(NudgeKind.Resume);

        service.OnActivated(new NudgeActivation(NudgeKind.Resume, Assert.Single(notifier.Shown).Id, NudgeResponse.TurnOff));

        Assert.False(_config.ResumeEnabled);
        Assert.True(_config.AwayReturnEnabled);
        Assert.False(JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_config.FilePath))!.ResumeEnabled);
        Assert.Empty(_broughtBack);
    }

    /// <summary>Polls a minute apart with <paramref name="sample"/> in front as <paramref name="handle"/>; the next poll's time.</summary>
    private static DateTime InFront(NudgeService service, DateTime from, ActivitySample sample, nint handle, int minutes,
        IReadOnlyCollection<string>? callApps = null)
    {
        for (var m = 0; m < minutes; m++)
            service.OnPoll(from.AddMinutes(m), TimeSpan.FromMinutes(2), isLocked: false, isPresent: true, sample,
                foregroundHandle: handle, callApps: callApps);
        return from.AddMinutes(minutes);
    }

    /// <summary>Gone from <paramref name="left"/> for <paramref name="minutes"/>, back with the Teams chat in front; waits for the away toast.</summary>
    private static async Task AwayFrom(NudgeService service, DateTime left, int minutes)
    {
        var gap = TimeSpan.FromMinutes(2);
        service.OnPoll(left, gap, isLocked: false, isPresent: false, null, awayFromUtc: left);
        for (var m = 1; m < minutes; m++) service.OnPoll(left.AddMinutes(m), gap, isLocked: false, isPresent: false, null);
        service.OnPoll(left.AddMinutes(minutes), gap, isLocked: false, isPresent: true, TeamsChat, foregroundHandle: 303);
        await service.AwayShown;
    }

    // ---- helpers ---------------------------------------------------------

    /// <summary>
    /// Present at <paramref name="left"/>, gone from then — the first away poll says so, as the poll loop does — polls a minute
    /// apart, back <paramref name="minutes"/> later; then waits for the toast's read of what the server knows.
    /// </summary>
    private static async Task AwayFor(NudgeService service, DateTime left, int minutes)
    {
        var gap = TimeSpan.FromMinutes(2);
        service.OnPoll(left, gap, isLocked: false, isPresent: true, new ActivitySample { ProcessName = "code", WindowTitle = "Chapter 2" });
        service.OnPoll(left.AddMinutes(1), gap, isLocked: false, isPresent: false, null, awayFromUtc: left);
        for (var m = 2; m < minutes; m++) service.OnPoll(left.AddMinutes(m), gap, isLocked: false, isPresent: false, null);
        service.OnPoll(left.AddMinutes(minutes), gap, isLocked: false, isPresent: true, new ActivitySample { ProcessName = "code", WindowTitle = "Chapter 2" });
        await service.AwayShown;
    }

    /// <summary>Minutes spent on the YouTube activity, outside any block unless one is given, answered as the send loop would.</summary>
    private void YouTubeMinutes(NudgeService service, int count, PlannedBlock? block = null)
    {
        ResolvedTime[] youTube = [new() { Target = "Activity", ActivityId = 7, Name = "YouTube", ActiveSeconds = 60, OnPlan = block is null ? null : false }];
        for (var i = 0; i < count; i++)
        {
            var windowStart = _start;
            _start = _start.AddMinutes(1);
            service.OnMinuteResolved(windowStart.AddSeconds(65),
                new MinuteVerdict(windowStart, block, block is null ? null : false, block is null ? null : "YouTube", youTube));
        }
    }

    /// <summary>
    /// A zone in which it is about noon now, so the two hours of minutes these tests replay never cross the chime's local
    /// midnight, whenever the suite runs.
    /// </summary>
    private static TimeZoneInfo NoonNow()
    {
        var offset = TimeSpan.FromMinutes(Math.Round((TimeSpan.FromHours(12) - DateTime.UtcNow.TimeOfDay).TotalMinutes));
        return TimeZoneInfo.CreateCustomTimeZone("noon-now", offset, "noon-now", "noon-now");
    }

    private (NudgeService Service, FakeNotifier Notifier, List<Uri> Opened) Create()
    {
        var config = _config = new AppConfig
        {
            FilePath = Path.Combine(_dir, "config.json"),
            DriftNudgesEnabled = true,
            QuietWhenFullscreen = false,
            QuietWhenMicrophoneInUse = false,
            WebAppUrl = "https://app.test"
        };
        var notifier = new FakeNotifier();
        var opened = new List<Uri>();
        var service = new NudgeService(config, uiContext: null, _ => notifier, opened.Add, Path.Combine(_dir, "drift.json"),
            signIn: () => _signIns++, openFolder: _folders.Add,
            startBlock: id =>
            {
                _startedBlocks.Enqueue(id);
                return Task.FromResult(true);
            },
            skipBlock: id =>
            {
                _skippedBlocks.Enqueue(id);
                return Task.FromResult(true);
            },
            zone: _zone,
            capture: () => _captureBoxes++,
            reportBreak: _breakReports.Add,
            resume: () => _resumes++,
            reportAway: _awayAnswers.Add,
            readAway: (fromUtc, toUtc, _) =>
            {
                lock (_awayReads) _awayReads.Add((fromUtc, toUtc));
                return Task.FromResult(_awayKnown);
            },
            noteStop: _stopNoteBoxes.Add,
            microphoneInUse: () => _microphone,
            isWindowOpen: w => !_closedWindows.Contains(w.Handle),
            bringBack: h =>
            {
                _broughtBack.Add(h);
                return true;
            });
        _services.Add(service);
        return (service, notifier, opened);
    }

    private static PlannedBlock Block(long id, string name, DateTime startsUtc, int minutes) => new()
    {
        PlannerTaskId = id, ActivityId = id * 10, ActivityName = name, StartsAtUtc = startsUtc, EndsAtUtc = startsUtc.AddMinutes(minutes)
    };

    private static DateTime NextMinute()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(1);
    }

    private static MinuteVerdict Verdict(DateTime windowStart, PlannedBlock? block, bool? onPlan) =>
        new(windowStart, block, onPlan, onPlan == false ? "YouTube" : null);

    /// <summary>A poll that finds someone at the computer.</summary>
    private static void Present(NudgeService service, DateTime nowUtc) =>
        service.OnPoll(nowUtc, TimeSpan.FromSeconds(30), isLocked: false, isPresent: true,
            new ActivitySample { ProcessName = "code", WindowTitle = "Chapter 2", ProductName = "VS Code" });

    private static UploadSnapshot Stalled(DateTime nowUtc) =>
        new(HasSession: true, IsPaused: false, PendingWindows: 90, OldestPendingUtc: nowUtc.AddHours(-25), RejectedWindows: 0);

    private void OffPlan(NudgeService service, int minutes) => Minutes(service, minutes, onPlan: false);

    /// <summary>
    /// Minute windows from <see cref="_start"/> on, each answered 65 s after it began, as the send loop would; with
    /// <paramref name="withPlan"/>, the answer carries Thesis as the block covering it, not started, as a server with the
    /// start ramp sends it.
    /// </summary>
    private void Minutes(NudgeService service, int count, bool onPlan, bool withPlan = false)
    {
        for (var i = 0; i < count; i++)
        {
            var windowStart = _start;
            _start = _start.AddMinutes(1);
            service.OnMinuteResolved(windowStart.AddSeconds(65), new MinuteVerdict(windowStart, Thesis, onPlan, onPlan ? null : "YouTube"),
                withPlan ? new PlanView(windowStart, [Thesis], null, false, onPlan) : null);
        }
    }

    public void Dispose()
    {
        foreach (var service in _services) service.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class FakeNotifier : INudgeNotifier
    {
        public List<Nudge> Shown { get; } = [];
        public List<NudgeKind> Removed { get; } = [];

        public void Show(Nudge nudge) => Shown.Add(nudge);
        public void Remove(NudgeKind kind) => Removed.Add(kind);
        public void Dispose() { }
    }
}
