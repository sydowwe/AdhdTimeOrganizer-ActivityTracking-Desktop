using System.Net;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>
/// "Where I stopped" (prompt 27), pure: one line typed as a block ends — "section 3.2" — kept on the server on that block, and
/// shown at the start of the next block of the same activity ("Last time: section 3.2"), so its first minutes don't go to
/// working out where things were. Offered on the block-end heads-up and from the tray while a block covers now.
/// </summary>
/// <remarks>
/// The note is user-authored: it goes to the queue and the server, and is never logged — the capture box's rule. Which note a
/// block carries is the server's decision (<c>lastStopNote</c> on the heartbeat's blocks); the tracker only shows it.
/// </remarks>
public static class StopNote
{
    /// <summary>The server's bound (<c>StopNoteRules.MaxLength</c>): longer is a 400, a note kept and never delivered.</summary>
    public const int MaxLength = 200;

    /// <summary>How much of a note a toast or a menu line shows; the rest is cut at a word with "…".</summary>
    public const int ShownLength = 60;

    /// <summary>
    /// The typed text as it is queued: one line with single spaces (as the server stores it), null when nothing is left, and
    /// cut to <see cref="MaxLength"/> without splitting a surrogate pair.
    /// </summary>
    public static string? Prepare(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var text = string.Join(' ', typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length <= MaxLength) return text;

        var cut = MaxLength;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd();
    }

    /// <summary>
    /// A note can be written only for a planner task. The tray's test toast names a made-up block (a negative id): its button
    /// still opens the box, so it can be tried by hand, but nothing is queued — the server would refuse it for good.
    /// </summary>
    public static bool CanWrite(long plannerTaskId) => plannerTaskId > 0;

    /// <summary>
    /// The planned block now, from the newest minute the server resolved, while it is as fresh as the drift nudge trusts one:
    /// a block already started wins over one merely planned. Null with no fresh minute or no block covering now. What the tray
    /// offers a note for and the capture box's plan line names.
    /// </summary>
    public static PlannedBlock? CurrentBlock(ResolvedMinute? last, DateTime nowUtc)
    {
        if (last is null || last.WindowStartUtc < nowUtc - DriftPolicy.FreshFor) return null;

        return last.Response.Planned
            .Where(b => b.EndsAtUtc > nowUtc && b.ActivityName.Length > 0)
            .OrderByDescending(b => b.InProgress)
            .ThenBy(b => b.EndsAtUtc)
            .FirstOrDefault();
    }

    /// <summary>
    /// A note as a toast or a menu shows it: at most <see cref="ShownLength"/> characters, cut at the last space before that
    /// (or mid-word, when a word fills it) and marked with "…". Null for no note.
    /// </summary>
    public static string? Shorten(string? note, int max = ShownLength)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var text = note.Trim();
        if (text.Length <= max) return text;

        var room = max - 1; // the ellipsis
        if (char.IsHighSurrogate(text[room - 1])) room--;
        var space = text.LastIndexOf(' ', room);
        var cut = space > room / 2 ? space : room;
        return text[..cut].TrimEnd(' ', ',', ';', ':', '.', '-', '—') + "…";
    }

    /// <summary>"Last time: section 3.2" for the start ramp's body; null when the block carries no note.</summary>
    public static string? LastTimeLine(string? note) => Shorten(note) is { } shown ? $"Last time: {shown}" : null;

    /// <summary>"Note where I stopped on Thesis…", the tray's item while a block covers now; the name cut like a button label.</summary>
    public static string TrayItemText(PlannedBlock block) =>
        $"Note where I stopped on {Shorten(block.ActivityName, NudgeToast.MaxAnswerLabel)}…";

    /// <summary>"Thesis · last time: section 3.2", the tray's line while a block carrying a note covers now; else null.</summary>
    public static string? TrayLine(PlannedBlock? block) =>
        block is not null && Shorten(block.LastStopNote) is { } shown ? $"{block.ActivityName} · last time: {shown}" : null;

    /// <summary>
    /// What the box says in "stopped at" mode: a title, the question with the block's name, and the last note as a reminder
    /// of what is being replaced. The block's name and the note are user-authored, shown only on screen.
    /// </summary>
    public static CaptureBoxText Box(PlannedBlock block)
    {
        var lines = new List<string> { $"Where did you stop on {block.ActivityName}? One line, for the next time." };
        if (Shorten(block.LastStopNote) is { } last) lines.Add($"Last time: {last}");
        return new CaptureBoxText(
            Title: "Note where I stopped",
            Lines: lines,
            AccessibleName: "Where I stopped",
            Hint: "Enter keeps it for the next block · Esc cancels",
            MaxLength: MaxLength);
    }

    /// <summary>
    /// What a stop note's answer means for the queue. As a capture's, except a 404 carrying <c>noBlock</c>: the block is gone
    /// (deleted while the note waited), so the note is kept on disk as refused and never sent again. A bare 404 is a server from
    /// before the route, waited out like a capture's.
    /// </summary>
    public static CaptureSendResult Classify(HttpStatusCode statusCode, string? problemReason) =>
        (int)statusCode == 404 && problemReason == StopNoteProblem.NoBlock
            ? CaptureSendResult.Refused
            : (int)statusCode == 409 ? CaptureSendResult.Later : CaptureQueue.Classify(statusCode);
}

/// <summary>
/// What the capture box shows: its title, the lines above the text box, the text box's accessible name, the hint under it and
/// how much it takes. A thought's (<see cref="ForThought"/>) or a stop note's (<see cref="StopNote.Box"/>).
/// </summary>
public sealed record CaptureBoxText(string Title, IReadOnlyList<string> Lines, string AccessibleName, string Hint, int MaxLength)
{
    /// <param name="planLine">"Thesis until 11:30 — park it and get back", or null for no line.</param>
    public static CaptureBoxText ForThought(string? planLine) => new(
        Title: "Capture a thought",
        Lines: planLine is null ? [] : [planLine],
        AccessibleName: "Thought",
        Hint: "Enter parks it on your capture list · Esc cancels",
        MaxLength: CaptureQueue.MaxTextLength);
}
