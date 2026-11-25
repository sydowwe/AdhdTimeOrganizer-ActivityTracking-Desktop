using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Native;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The capture box's pure rules (desktop prompt 08): the hotkey as typed in Settings, where focus goes back, what the tracker
/// credits while the box is in front, the plan line, and the tray item's text.
/// </summary>
public class CaptureFocusTests
{
    private static readonly DateTime Now = new(2026, 11, 8, 10, 0, 30, DateTimeKind.Utc);

    // ---- the hotkey ---------------------------------------------------------

    [Theory]
    [InlineData("Win+Alt+N", HotkeyModifiers.Win | HotkeyModifiers.Alt, 'N', "Win+Alt+N")]
    [InlineData(" alt + WIN + n ", HotkeyModifiers.Win | HotkeyModifiers.Alt, 'N', "Win+Alt+N")]
    [InlineData("Ctrl+Shift+Space", HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 0x20, "Ctrl+Shift+Space")]
    [InlineData("Control+Alt+F9", HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, 0x78, "Ctrl+Alt+F9")]
    [InlineData("Win+Shift+F24", HotkeyModifiers.Win | HotkeyModifiers.Shift, 0x87, "Win+Shift+F24")]
    [InlineData("Ctrl+7", HotkeyModifiers.Ctrl, '7', "Ctrl+7")]
    public void AChord_IsParsed_AndWrittenTheOneWay(string text, HotkeyModifiers modifiers, uint key, string canonical)
    {
        var chord = HotkeyChord.TryParse(text);

        Assert.Equal(new HotkeyChord(modifiers, key), chord);
        Assert.Equal(canonical, chord!.ToString());
    }

    /// <summary>A bare key or Shift alone would take a character from every app; the rest is not a chord at all.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("N")]
    [InlineData("Shift+N")]
    [InlineData("Win+Win+N")]
    [InlineData("Win+Alt+")]
    [InlineData("Win+Alt+Enter")]
    [InlineData("Win+Alt+F25")]
    [InlineData("Hyper+N")]
    public void NotAChord_IsNull(string? text) => Assert.Null(HotkeyChord.TryParse(text));

    /// <summary>The Settings box records a press (prompt 22.4); what it writes parses back to the same chord.</summary>
    [Theory]
    [InlineData(HotkeyModifiers.Win | HotkeyModifiers.Alt, 'N', "Win+Alt+N")]
    [InlineData(HotkeyModifiers.Ctrl | HotkeyModifiers.Shift, 0x20, "Ctrl+Shift+Space")]
    [InlineData(HotkeyModifiers.Alt, 0x78, "Alt+F9")]
    [InlineData(HotkeyModifiers.Ctrl, '7', "Ctrl+7")]
    public void APressedChord_IsRecorded_AsItIsWritten(HotkeyModifiers modifiers, uint key, string text)
    {
        var chord = HotkeyChord.FromKeys(modifiers, key);

        Assert.Equal(text, chord?.ToString());
        Assert.Equal(chord, HotkeyChord.TryParse(text));
    }

    /// <summary>Typing (Shift is typing too), a modifier on its own, and keys a chord can't end in are left to the box.</summary>
    [Theory]
    [InlineData(HotkeyModifiers.None, 'N')]
    [InlineData(HotkeyModifiers.Shift, 'N')]
    [InlineData(HotkeyModifiers.Ctrl, 0x11)] // Ctrl itself, before the key
    [InlineData(HotkeyModifiers.Win | HotkeyModifiers.Alt, 0x5B)] // the Win key
    [InlineData(HotkeyModifiers.Ctrl, 0x09)] // Tab
    [InlineData(HotkeyModifiers.Alt, 0x0D)] // Enter
    [InlineData(HotkeyModifiers.Ctrl, 0x60)] // numpad 0
    public void APressThatIsNoChord_IsNotRecorded(HotkeyModifiers modifiers, uint key) =>
        Assert.Null(HotkeyChord.FromKeys(modifiers, key));

    [Fact]
    public void TheDefault_IsAChord_AndTheConfigsDefault()
    {
        Assert.NotNull(HotkeyChord.TryParse(HotkeyChord.Default));
        Assert.Equal(HotkeyChord.Default, new AppConfig().CaptureHotkey); // never saved: the user's config.json is not touched
    }

    // ---- focus and the tracker ----------------------------------------------

    /// <summary>A tray click: the menu and the taskbar are newest, and the window before them is where the user was.</summary>
    [Fact]
    public void TheReturnTarget_IsTheNewestEligibleWindow()
    {
        nint menu = 1, taskbar = 2, editor = 3, browser = 4;

        Assert.Equal(editor, CaptureFocus.PickReturnTarget([menu, taskbar, editor, browser], h => h is 3 or 4));
        Assert.Equal(nint.Zero, CaptureFocus.PickReturnTarget([menu, nint.Zero], _ => false));
        Assert.Equal(browser, CaptureFocus.PickReturnTarget([nint.Zero, browser], _ => true));
    }

    [Fact]
    public void WhileTheBoxIsInFront_TheTrackerSeesTheWindowItReturnsTo()
    {
        nint box = 10, editor = 3, other = 7, browser = 4;

        Assert.Equal(editor, StandIn(box, box, editor));
        Assert.Equal(nint.Zero, StandIn(box, box, nint.Zero)); // nothing recorded in front
        Assert.Equal(other, StandIn(other, box, editor));      // the box open, but the user went elsewhere
        Assert.Equal(other, StandIn(other, nint.Zero, nint.Zero));

        // The box is one of the tracker's own windows, but it stands for its own return target, not for the window before it.
        Assert.Equal(editor, CaptureFocus.StandIn(box, box, editor, _ => true, () => browser));
    }

    /// <summary>Review L16: the tray's menu and Settings were credited to the tracker itself, 41 s and 14 switches in a minute.</summary>
    [Fact]
    public void WhileAnotherOwnWindowIsInFront_TheTrackerSeesTheWindowBeforeIt()
    {
        nint menu = 20, settings = 21, editor = 3;
        var asked = 0;

        Assert.Equal(editor, CaptureFocus.StandIn(menu, nint.Zero, nint.Zero, h => h is 20 or 21, () => { asked++; return editor; }));
        Assert.Equal(editor, CaptureFocus.StandIn(settings, nint.Zero, nint.Zero, h => h is 20 or 21, () => editor));
        Assert.Equal(nint.Zero, CaptureFocus.StandIn(menu, nint.Zero, nint.Zero, _ => true, () => nint.Zero)); // nothing before it

        // Another app's window is itself, and the window before is not even looked for.
        Assert.Equal(editor, CaptureFocus.StandIn(editor, nint.Zero, nint.Zero, h => h is 20 or 21, () => { asked++; return menu; }));
        Assert.Equal(nint.Zero, CaptureFocus.StandIn(nint.Zero, nint.Zero, nint.Zero, _ => true, () => { asked++; return editor; }));
        Assert.Equal(1, asked);
    }

    private static nint StandIn(nint foreground, nint box, nint returnTarget) =>
        CaptureFocus.StandIn(foreground, box, returnTarget, _ => false, () => nint.Zero);

    // ---- the plan line --------------------------------------------------------

    [Fact]
    public void ThePlanLine_NamesTheBlockNow_AndWhenItEnds()
    {
        var line = CaptureFocus.PlanLine(Minute(Now.AddSeconds(-90), Block("Thesis", 11, 30)), Now, TimeZoneInfo.Utc);

        Assert.Equal("Thesis until 11:30 — park it and get back", line);
    }

    [Fact]
    public void ThePlanLine_PrefersTheStartedBlock_AndSkipsOneAlreadyOver()
    {
        var over = Block("Email", 10, 0);
        var planned = Block("Reading", 10, 45);
        var started = Block("Thesis", 11, 30) with { InProgress = true };

        Assert.StartsWith("Thesis until", CaptureFocus.PlanLine(Minute(Now.AddMinutes(-1), over, planned, started), Now, TimeZoneInfo.Utc));
        Assert.StartsWith("Reading until", CaptureFocus.PlanLine(Minute(Now.AddMinutes(-1), over, planned), Now, TimeZoneInfo.Utc));
    }

    /// <summary>The drift nudge's freshness: an answer older than that may describe a plan since changed — no line beats a wrong one.</summary>
    [Fact]
    public void ThePlanLine_IsNull_WithoutAFreshMinuteOrABlock()
    {
        Assert.Null(CaptureFocus.PlanLine(null, Now, TimeZoneInfo.Utc));
        Assert.Null(CaptureFocus.PlanLine(Minute(Now - DriftPolicy.FreshFor - TimeSpan.FromSeconds(1), Block("Thesis", 11, 30)), Now, TimeZoneInfo.Utc));
        Assert.Null(CaptureFocus.PlanLine(Minute(Now.AddMinutes(-1)), Now, TimeZoneInfo.Utc));
    }

    // ---- the tray item ----------------------------------------------------------

    [Fact]
    public void TheTrayItem_SaysWhatIsWrong_InCountsOnly()
    {
        Assert.Equal("Capture a thought…", TrayApplicationContext.DescribeCaptureItem(HotkeyRegistration.Registered, "Win+Alt+N", new CaptureStatus(0, 0, null)));
        Assert.Equal("Capture a thought… (Win+Alt+N is used by another app)",
            TrayApplicationContext.DescribeCaptureItem(HotkeyRegistration.Taken, "Win+Alt+N", null));
        Assert.Equal("Capture a thought… (2 waiting to upload)",
            TrayApplicationContext.DescribeCaptureItem(HotkeyRegistration.Off, "", new CaptureStatus(2, 0, null)));
        Assert.Equal("Capture a thought… (Win+Alt+N is used by another app; 1 waiting: the server can't take them yet)",
            TrayApplicationContext.DescribeCaptureItem(HotkeyRegistration.Taken, "Win+Alt+N", new CaptureStatus(1, 0, CaptureSendResult.NotSupported)));
        Assert.Equal("Capture a thought… (1 waiting: add a task priority in the web app)",
            TrayApplicationContext.DescribeCaptureItem(HotkeyRegistration.Registered, "Win+Alt+N", new CaptureStatus(1, 3, CaptureSendResult.NoPriority)));
    }

    /// <summary>Review M8: a refused thought was kept on disk but never shown, so the user believed it delivered.</summary>
    [Fact]
    public void RefusedThoughts_GetTheirOwnTrayItem_InCountsOnly()
    {
        Assert.Null(TrayApplicationContext.DescribeRefusedCaptures(null));
        Assert.Null(TrayApplicationContext.DescribeRefusedCaptures(new CaptureStatus(2, 0, null)));
        Assert.Equal("1 thought the server refused — open folder",
            TrayApplicationContext.DescribeRefusedCaptures(new CaptureStatus(0, 1, null)));
        Assert.Equal("3 thoughts the server refused — open folder",
            TrayApplicationContext.DescribeRefusedCaptures(new CaptureStatus(1, 3, CaptureSendResult.NoPriority)));
    }

    private static PlannedBlock Block(string name, int endHour, int endMinute) => new()
    {
        PlannerTaskId = name.Length,
        ActivityId = 12,
        ActivityName = name,
        StartsAtUtc = new DateTime(2026, 11, 8, 9, 0, 0, DateTimeKind.Utc),
        EndsAtUtc = new DateTime(2026, 11, 8, endHour, endMinute, 0, DateTimeKind.Utc)
    };

    private static ResolvedMinute Minute(DateTime windowStartUtc, params PlannedBlock[] planned) =>
        new(windowStartUtc, new HeartbeatResponse { Planned = [.. planned] });
}
