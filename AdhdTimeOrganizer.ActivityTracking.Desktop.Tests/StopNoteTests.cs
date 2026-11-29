using System.Net;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// "Where I stopped" (prompt 27): what is queued, when it is offered from the tray, how it is shown, and what each answer
/// means. The toast's button is <see cref="NudgeToastTests"/>'s, the press <see cref="BlockEndPolicyTests"/>' and the queue's
/// waiting <see cref="CaptureDeliveryTests"/>'.
/// </summary>
public class StopNoteTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Prepare_FoldsToOneLine_AndCutsToTheServersBound()
    {
        Assert.Equal("section 3.2, the proof", StopNote.Prepare("  section 3.2,\r\n  the  proof "));
        Assert.Null(StopNote.Prepare(" \r\n "));
        Assert.Null(StopNote.Prepare(null));
        Assert.Equal(StopNote.MaxLength, StopNote.Prepare(new string('a', 500))!.Length);

        // A surrogate pair straddling the bound is not split.
        var emoji = new string('a', StopNote.MaxLength - 1) + "\U0001F600";
        Assert.Equal(new string('a', StopNote.MaxLength - 1), StopNote.Prepare(emoji));
    }

    /// <summary>The test toast's made-up block can open the box but never queue: the server would refuse the note for good.</summary>
    [Theory]
    [InlineData(7, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    public void CanWrite_OnlyForAPlannerTask(long plannerTaskId, bool expected) =>
        Assert.Equal(expected, StopNote.CanWrite(plannerTaskId));

    /// <summary>The tray offers a note while a fresh minute names a block covering now — a started one first — and not otherwise.</summary>
    [Fact]
    public void TheTray_OffersANote_ForTheBlockCoveringNow()
    {
        var planned = Block(1, "Reading", Now.AddMinutes(45));
        var started = Block(2, "Thesis", Now.AddMinutes(30)) with { InProgress = true };
        var over = Block(3, "Email", Now.AddMinutes(-1));

        Assert.Equal(2, StopNote.CurrentBlock(Minute(Now.AddMinutes(-1), over, planned, started), Now)!.PlannerTaskId);
        Assert.Equal(1, StopNote.CurrentBlock(Minute(Now.AddMinutes(-1), over, planned), Now)!.PlannerTaskId);
        Assert.Null(StopNote.CurrentBlock(Minute(Now.AddMinutes(-1), over), Now));
        Assert.Null(StopNote.CurrentBlock(Minute(Now - DriftPolicy.FreshFor - TimeSpan.FromSeconds(1), started), Now));
        Assert.Null(StopNote.CurrentBlock(null, Now));

        Assert.Equal("Note where I stopped on Thesis…", StopNote.TrayItemText(started));
    }

    [Fact]
    public void TheTraysLine_SaysWhatTheLastBlockLeft_OnlyWhenThereIsANote()
    {
        var block = Block(2, "Thesis", Now.AddMinutes(30));

        Assert.Equal("Thesis · last time: section 3.2", StopNote.TrayLine(block with { LastStopNote = "section 3.2" }));
        Assert.Null(StopNote.TrayLine(block));
        Assert.Null(StopNote.TrayLine(null));
    }

    /// <summary>Cut at a word, never mid-word when a space is near, and never with a dangling comma before the "…".</summary>
    [Fact]
    public void Shorten_CutsCleanly()
    {
        Assert.Equal("section 3.2", StopNote.Shorten("  section 3.2 "));
        Assert.Equal("the related work…", StopNote.Shorten("the related work, then figures", 18));
        Assert.Equal("the related work…", StopNote.Shorten("the related work, then figures", 20));
        Assert.Equal(new string('x', 9) + "…", StopNote.Shorten(new string('x', 30), 10));
        Assert.Null(StopNote.Shorten("  "));
    }

    /// <summary>The box in "stopped at" mode asks about the block by name and shows what the last note said.</summary>
    [Fact]
    public void TheBox_AsksAboutTheBlock_AndShowsTheLastNote()
    {
        var box = StopNote.Box(Block(2, "Thesis", Now.AddMinutes(5)) with { LastStopNote = "section 3.2" });

        Assert.Equal("Note where I stopped", box.Title);
        Assert.Equal(["Where did you stop on Thesis? One line, for the next time.", "Last time: section 3.2"], box.Lines);
        Assert.Equal(StopNote.MaxLength, box.MaxLength);
        Assert.Single(StopNote.Box(Block(2, "Thesis", Now.AddMinutes(5))).Lines);
    }

    /// <summary>
    /// A 404 with <c>noBlock</c> is a block gone: refused, kept, never sent again. A bare 404 is a server from before the route:
    /// waited out. The rest is a capture's reading.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.NoContent, null, CaptureSendResult.Delivered)]
    [InlineData(HttpStatusCode.NotFound, "noBlock", CaptureSendResult.Refused)]
    [InlineData(HttpStatusCode.NotFound, null, CaptureSendResult.NotSupported)]
    [InlineData(HttpStatusCode.BadRequest, null, CaptureSendResult.Refused)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, CaptureSendResult.Later)]
    [InlineData(HttpStatusCode.Conflict, null, CaptureSendResult.Later)]
    public void Classify_TellsAGoneBlockFromAnOldServer(HttpStatusCode code, string? reason, CaptureSendResult expected) =>
        Assert.Equal(expected, StopNote.Classify(code, reason));

    private static PlannedBlock Block(long id, string name, DateTime endsUtc) => new()
    {
        PlannerTaskId = id, ActivityId = id * 10, ActivityName = name, StartsAtUtc = endsUtc.AddMinutes(-60), EndsAtUtc = endsUtc
    };

    private static ResolvedMinute Minute(DateTime windowStartUtc, params PlannedBlock[] planned) =>
        new(windowStartUtc, new HeartbeatResponse { Planned = [.. planned] });
}
