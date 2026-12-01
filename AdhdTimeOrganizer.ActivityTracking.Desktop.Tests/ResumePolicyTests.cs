using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// "Before the call: thesis.docx — back to it?" (prompt 28): which window is worth returning to — the longest stay in the half
/// hour before, the interrupting app left out, a closed window, a hidden title, nothing worth it — each trigger (a call, an
/// absence, a break the user started), a restart, and the interplay with the away question's toast.
/// </summary>
public class ResumePolicyTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The poll loop's credited gap: polls a minute apart here are all seen.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromMinutes(2);

    private static readonly ResumeSettings On = new(true);

    private static readonly ResumeWindow Thesis = new(101, "WINWORD", "Word", "thesis.docx", TitleHidden: false);
    private static readonly ResumeWindow Chat = new(202, "slack", "Slack", "general", TitleHidden: false);
    private static readonly ResumeWindow Teams = new(303, "ms-teams", "Microsoft Teams", "Chat", TitleHidden: false);
    private static readonly ResumeWindow Docs = new(404, "chrome", "Google Chrome", "Thesis notes", TitleHidden: false);
    private static readonly ResumeWindow YouTube = Docs with { Title = "YouTube" }; // the same browser window, another tab
    private static readonly ResumeWindow Bank = new(505, "firefox", "Firefox", "Firefox - PRIVATE", TitleHidden: true);

    /// <summary>In front during and after a call unless a test says otherwise: a window none of them offers.</summary>
    private static readonly ResumeWindow Phone = new(606, "PhoneExperienceHost", "Phone Link", "Call", TitleHidden: false);

    // ---- which window ------------------------------------------------------------------------------------------------

    [Fact]
    public void AfterACall_TheLongestStayInTheHalfHourBefore_IsOffered()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Chat, 12);
        t = Stay(policy, t, Thesis, 15);

        t = Call(policy, t, 20, Teams);

        var nudge = TakeDue(policy, t);
        Assert.NotNull(nudge);
        Assert.Equal(NudgeKind.Resume, nudge.Kind);
        Assert.Equal(new ResumeDetails(ResumeTrigger.Call, Thesis, TimeSpan.FromMinutes(15)), nudge.Resume);
        Assert.Equal(TimeSpan.FromMinutes(15), nudge.Length);
        Assert.Null(TakeDue(policy, t.AddMinutes(1))); // once
    }

    /// <summary>Time in front adds up: a glance at the chat in the middle doesn't reset the stay.</summary>
    [Fact]
    public void AStay_IsTheTotalInFront_NotTheLongestUnbrokenStretch()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 6);
        t = Stay(policy, t, Chat, 2);
        t = Stay(policy, t, Thesis, 6);

        t = Call(policy, t, 15);

        Assert.Equal((Thesis, TimeSpan.FromMinutes(12)), Offered(policy, t));
    }

    /// <summary>Only the look back counts: an hour in a window that ended 25 minutes before the call is 5 minutes of it.</summary>
    [Fact]
    public void OnlyTheHalfHourBeforeTheInterruptionCounts()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 60);
        t = Stay(policy, t, Chat, 25);

        t = Call(policy, t, 15);

        Assert.Equal((Chat, TimeSpan.FromMinutes(25)), Offered(policy, t));
    }

    [Fact]
    public void LessThanTenMinutesInAnyWindow_NothingIsOffered()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 9);
        t = Stay(policy, t, Docs, 9);
        t = Stay(policy, t, Chat, 9);

        t = Call(policy, t, 15);

        Assert.Null(TakeDue(policy, t));
    }

    /// <summary>The app that held the microphone is the interruption, not the work: its own chat before the call is left out.</summary>
    [Fact]
    public void TheCallAppItself_IsNeverOffered()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 11);
        t = Stay(policy, t, Teams, 18);

        t = Call(policy, t, 20, Teams);

        Assert.Equal((Thesis, TimeSpan.FromMinutes(11)), Offered(policy, t));
    }

    /// <summary>A browser keeps one window for every tab: docs and YouTube in it are two stays, named by their titles.</summary>
    [Fact]
    public void OneBrowserWindow_IsOneStayPerTitle()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Docs, 12);
        t = Stay(policy, t, YouTube, 9);
        t = Stay(policy, t, Docs, 2);

        t = Call(policy, t, 15);

        Assert.Equal((Docs, TimeSpan.FromMinutes(14)), Offered(policy, t));
    }

    [Fact]
    public void AClosedWindow_IsNotOffered_NorTheNextLongest()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Chat, 11);
        t = Stay(policy, t, Thesis, 15);

        t = Call(policy, t, 15);

        Assert.Null(policy.TakeDue(t, On, isPresent: true, () => false, w => w != Thesis));
        Assert.Null(TakeDue(policy, t.AddMinutes(1))); // settled, not held
    }

    /// <summary>A window under a hide-title rule is offered like any other; it is the toast that names only its app.</summary>
    [Fact]
    public void AHiddenTitle_IsOffered_AndKnownToBeHidden()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Bank, 12);

        t = Call(policy, t, 15);

        var (window, _) = Offered(policy, t);
        Assert.True(window.TitleHidden);
        Assert.Equal("Firefox", window.AppName);
    }

    /// <summary>Back in the window already by the time the toast would show: nothing to say.</summary>
    [Fact]
    public void BackInTheWindowAlready_NothingIsSaid()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15, inFrontDuringCall: Thesis);

        Assert.Null(TakeDue(policy, t));
    }

    // ---- triggers ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public void ACall_CountsFromTenMinutes(int minutes, bool offered)
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);

        t = Call(policy, t, minutes);

        Assert.Equal(offered, TakeDue(policy, t) is not null);
    }

    /// <summary>A locked screen says nothing about the microphone: it neither ends the call nor starts one.</summary>
    [Fact]
    public void ALock_DoesNotEndACall()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        for (var m = 0; m < 5; m++) policy.Record(t.AddMinutes(m), Chat, microphoneInUse: true, ["ms-teams"], false, Gap);
        t = t.AddMinutes(5);
        for (var m = 0; m < 3; m++) policy.Record(t.AddMinutes(m), null, microphoneInUse: null, [], false, Gap); // locked
        t = t.AddMinutes(3);
        for (var m = 0; m < 3; m++) policy.Record(t.AddMinutes(m), Chat, microphoneInUse: true, [], false, Gap);
        t = t.AddMinutes(3);

        Assert.Null(TakeDue(policy, t)); // the call goes on
        policy.Record(t, Chat, microphoneInUse: false, [], false, Gap);

        Assert.Equal((Thesis, TimeSpan.FromMinutes(15)), Offered(policy, t));
    }

    /// <summary>An absence the away question doesn't ask about (its switch is off) gets the resume's own toast.</summary>
    [Fact]
    public void AnAbsence_IsAskedAboutFromWhereItBegan()
    {
        var policy = new ResumePolicy();
        var left = Stay(policy, T0, Thesis, 20);
        var back = AwayFor(policy, left, 40);

        policy.AbsenceEnded(left, back, askedAbout: false);
        policy.Record(back, Chat, false, [], false, Gap);

        var nudge = TakeDue(policy, back);
        Assert.Equal(new ResumeDetails(ResumeTrigger.Away, Thesis, TimeSpan.FromMinutes(20)), nudge?.Resume);
    }

    /// <summary>A break the user started from a nudge, from the poll that found it open to the one that found it over.</summary>
    [Fact]
    public void ABreakTheUserStarted_IsOneToo()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 25);
        for (var m = 0; m < 8; m++) policy.Record(t.AddMinutes(m), m == 0 ? Thesis : null, false, [], inStartedBreak: true, Gap);
        t = t.AddMinutes(8);

        policy.Record(t, Chat, false, [], inStartedBreak: false, Gap);

        Assert.Equal(new ResumeDetails(ResumeTrigger.Break, Thesis, TimeSpan.FromMinutes(25)), TakeDue(policy, t)?.Resume);
    }

    /// <summary>A restart starts the history empty: an interruption right after it finds nothing to point back at.</summary>
    [Fact]
    public void AfterARestart_TheHistoryIsEmpty_SoNothingIsOffered()
    {
        var policy = new ResumePolicy(); // a call already running when the tracker started
        var t = T0;
        for (var m = 0; m < 20; m++) policy.Record(t.AddMinutes(m), null, microphoneInUse: true, [], false, Gap);
        t = t.AddMinutes(20);

        policy.Record(t, Thesis, microphoneInUse: false, [], false, Gap);

        Assert.Null(TakeDue(policy, t));
    }

    /// <summary>A pause forgets the history, so nothing before it is offered after.</summary>
    [Fact]
    public void APause_ForgetsTheHistory()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 20);

        policy.Forget();
        t = Call(policy, t, 15);

        Assert.Null(TakeDue(policy, t));
    }

    // ---- when --------------------------------------------------------------------------------------------------------

    [Fact]
    public void HeldWhileQuietOrAway_ThenLetGoAfterHalfAnHour()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15);

        Assert.Null(policy.TakeDue(t, On, isPresent: true, () => true, _ => true));
        Assert.Null(policy.TakeDue(t.AddMinutes(5), On, isPresent: false, () => false, _ => true));
        Assert.NotNull(policy.TakeDue(t.AddMinutes(29), On, isPresent: true, () => false, _ => true));

        var policy2 = new ResumePolicy();
        var t2 = Stay(policy2, T0, Thesis, 15);
        t2 = Call(policy2, t2, 15);
        Assert.Null(policy2.TakeDue(t2.AddMinutes(31), On, isPresent: true, () => false, _ => true));
    }

    [Fact]
    public void ABlockStarting_Wins()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15);

        policy.BlockStarting();

        Assert.Null(TakeDue(policy, t));
    }

    [Fact]
    public void ANewerInterruption_ReplacesOneStillHeld()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15, Teams);
        // Still held (nobody looked); twenty minutes in the chat, then a second call.
        t = Stay(policy, t, Chat, 20);
        t = Call(policy, t, 12, Teams);

        Assert.Equal((Chat, TimeSpan.FromMinutes(20)), Offered(policy, t));
        Assert.Null(TakeDue(policy, t)); // the first one is gone
    }

    [Fact]
    public void SwitchedOff_NothingIsOffered_AndAToastStillOutIsWithdrawn()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15);
        Assert.NotNull(TakeDue(policy, t));

        Assert.Null(policy.TakeDue(t.AddMinutes(1), new ResumeSettings(false), isPresent: true, () => false, _ => true));
        Assert.True(policy.TakeWithdrawn());
        Assert.False(policy.TakeWithdrawn());
    }

    // ---- answers -----------------------------------------------------------------------------------------------------

    [Fact]
    public void BackToIt_BringsTheWindow_Once_AndNotNowBringsNothing()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15);
        var nudge = TakeDue(policy, t)!;

        Assert.Null(policy.Respond(NudgeKind.Resume, nudge.Id + 1, NudgeResponse.BackToIt, t)); // another toast
        Assert.Equal(Thesis, policy.Respond(NudgeKind.Resume, nudge.Id, NudgeResponse.BackToIt, t.AddMinutes(1)));
        Assert.Null(policy.Respond(NudgeKind.Resume, nudge.Id, NudgeResponse.BackToIt, t.AddMinutes(1))); // answered

        var other = new ResumePolicy();
        var t2 = Stay(other, T0, Thesis, 15);
        t2 = Call(other, t2, 15);
        var second = TakeDue(other, t2)!;
        Assert.Null(other.Respond(NudgeKind.Resume, second.Id, NudgeResponse.NotNow, t2));
    }

    [Fact]
    public void APressLongAfter_BringsNothing()
    {
        var policy = new ResumePolicy();
        var t = Stay(policy, T0, Thesis, 15);
        t = Call(policy, t, 15);
        var nudge = TakeDue(policy, t)!;

        Assert.Null(policy.Respond(NudgeKind.Resume, nudge.Id, NudgeResponse.BackToIt, t + ResumePolicy.AnswerFor + TimeSpan.FromMinutes(1)));
    }

    // ---- with the away question --------------------------------------------------------------------------------------

    /// <summary>
    /// After an absence the away question asks about, there is one toast: the window rides on the question, and its "Open …"
    /// press — answered on the away question's kind and id — brings it back.
    /// </summary>
    [Fact]
    public void AnAbsenceTheAwayQuestionAsks_RidesOnItsToast()
    {
        var policy = new ResumePolicy();
        var left = Stay(policy, T0, Thesis, 20);
        var back = AwayFor(policy, left, 40);
        policy.AbsenceEnded(left, back, askedAbout: true);
        policy.Record(back, Chat, false, [], false, Gap);

        Assert.Null(TakeDue(policy, back)); // no toast of its own

        var carried = policy.TakeForAway(awayNudgeId: 7, back, On, _ => true);
        Assert.Equal(new ResumeDetails(ResumeTrigger.Away, Thesis, TimeSpan.FromMinutes(20)), carried);
        Assert.Null(TakeDue(policy, back.AddMinutes(1)));
        Assert.Null(policy.Respond(NudgeKind.Resume, 7, NudgeResponse.BackToIt, back)); // the away toast's id, not its own
        Assert.Equal(Thesis, policy.Respond(NudgeKind.AwayReturn, 7, NudgeResponse.BackToIt, back.AddMinutes(1)));
    }

    /// <summary>An answer pressed on the away question settles the window it carried: nothing comes back later.</summary>
    [Fact]
    public void AnAnswerOnTheAwayQuestion_SettlesTheWindowItCarried()
    {
        var policy = new ResumePolicy();
        var left = Stay(policy, T0, Thesis, 20);
        var back = AwayFor(policy, left, 40);
        policy.AbsenceEnded(left, back, askedAbout: true);
        policy.TakeForAway(7, back, On, _ => true);

        Assert.Null(policy.Respond(NudgeKind.AwayReturn, 7, NudgeResponse.AwayAnswer, back));
        Assert.Null(policy.Detach(7, back));
    }

    /// <summary>The server settled the away question without a toast: the window gets one of its own.</summary>
    [Fact]
    public void AnAwayQuestionSettledWithoutAToast_GivesTheWindowItsOwn()
    {
        var policy = new ResumePolicy();
        var left = Stay(policy, T0, Thesis, 20);
        var back = AwayFor(policy, left, 40);
        policy.AbsenceEnded(left, back, askedAbout: true);
        policy.TakeForAway(7, back, On, _ => true);

        var own = policy.Detach(7, back);

        Assert.NotNull(own);
        Assert.Equal(NudgeKind.Resume, own.Kind);
        Assert.Equal(ResumeTrigger.Away, own.Resume!.Trigger);
        Assert.Equal(Thesis, policy.Respond(NudgeKind.Resume, own.Id, NudgeResponse.BackToIt, back));
    }

    [Fact]
    public void TheAwayQuestion_CarriesNothing_WhenTheWindowHasGone_OrTheUserIsBackInIt()
    {
        var gone = new ResumePolicy();
        var left = Stay(gone, T0, Thesis, 20);
        var back = AwayFor(gone, left, 40);
        gone.AbsenceEnded(left, back, askedAbout: true);
        Assert.Null(gone.TakeForAway(7, back, On, _ => false));

        var inIt = new ResumePolicy();
        left = Stay(inIt, T0, Thesis, 20);
        back = AwayFor(inIt, left, 40);
        inIt.Record(back, Thesis, false, [], false, Gap);
        inIt.AbsenceEnded(left, back, askedAbout: true);
        Assert.Null(inIt.TakeForAway(7, back, On, _ => true));
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    /// <summary><paramref name="minutes"/> in <paramref name="window"/>, polled a minute apart from <paramref name="from"/>; the next poll's time.</summary>
    private static DateTime Stay(ResumePolicy policy, DateTime from, ResumeWindow window, int minutes)
    {
        for (var m = 0; m < minutes; m++) policy.Record(from.AddMinutes(m), window, false, [], false, Gap);
        return from.AddMinutes(minutes);
    }

    /// <summary>
    /// A call of <paramref name="minutes"/> starting at <paramref name="from"/> (the microphone held, the call app in front, else
    /// <see cref="Phone"/>), then the poll that finds it free, <see cref="Phone"/> still in front unless a test says otherwise.
    /// Returns that poll's time.
    /// </summary>
    private static DateTime Call(ResumePolicy policy, DateTime from, int minutes, ResumeWindow? callApp = null,
        ResumeWindow? inFrontDuringCall = null)
    {
        string[] apps = callApp is null ? [] : [callApp.ProcessName];
        var inFront = inFrontDuringCall ?? callApp ?? Phone;
        for (var m = 0; m < minutes; m++) policy.Record(from.AddMinutes(m), inFront, microphoneInUse: true, apps, false, Gap);
        var end = from.AddMinutes(minutes);
        policy.Record(end, inFrontDuringCall ?? Phone, microphoneInUse: false, [], false, Gap);
        return end;
    }

    /// <summary>Away from <paramref name="left"/> for <paramref name="minutes"/>: polls that find nobody. Returns the return's time.</summary>
    private static DateTime AwayFor(ResumePolicy policy, DateTime left, int minutes)
    {
        for (var m = 0; m < minutes; m++) policy.Record(left.AddMinutes(m), null, false, [], false, Gap);
        return left.AddMinutes(minutes);
    }

    private static Nudge? TakeDue(ResumePolicy policy, DateTime nowUtc) =>
        policy.TakeDue(nowUtc, On, isPresent: true, () => false, _ => true);

    private static (ResumeWindow Window, TimeSpan Stay) Offered(ResumePolicy policy, DateTime nowUtc)
    {
        var nudge = TakeDue(policy, nowUtc);
        Assert.NotNull(nudge);
        return (nudge.Resume!.Window, nudge.Resume.Stay);
    }
}
