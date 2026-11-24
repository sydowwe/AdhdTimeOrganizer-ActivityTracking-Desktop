using System.Windows.Forms.Automation;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>What the forms share so a screen reader, the keyboard and the theme get them right (prompt 22, review L17).</summary>
internal static class FormAccessibility
{
    /// <summary>
    /// Shows <paramref name="message"/> in <paramref name="label"/> and has a screen reader say it: it reads a label when the
    /// focus lands on it, never when its text changes.
    /// </summary>
    public static void Announce(Label label, string message)
    {
        label.Text = message;
        if (message.Length > 0 && label.IsHandleCreated)
            label.AccessibilityObject.RaiseAutomationNotification(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, message);
    }

    /// <summary>"Start &amp;ramp:" → "Start ramp": a label's text as its field's name, without the mnemonic and the colon.</summary>
    public static string NameOf(string label) =>
        label.Replace("&&", "\0").Replace("&", "").Replace('\0', '&').Trim().TrimEnd(':').TrimEnd();

    /// <summary>
    /// Text that says something went wrong. <see cref="SystemColors"/> has no "error", and <c>Color.Red</c> ignored the theme:
    /// this is Windows' own critical red (#C42B1C on light, #FF99A4 on dark), and the theme's text colour under high
    /// contrast, which chooses every colour itself. Read it when the control is made.
    /// </summary>
    public static Color ErrorColor =>
        SystemInformation.HighContrast ? SystemColors.ControlText
        : Application.IsDarkModeEnabled ? Color.FromArgb(0xFF, 0x99, 0xA4)
        : Color.FromArgb(0xC4, 0x2B, 0x1C);

    /// <summary>Dark mode as the forms draw it: off under high contrast, which picks every colour itself.</summary>
    public static bool Dark => Application.IsDarkModeEnabled && !SystemInformation.HighContrast;

    /// <summary>
    /// A drop-down list that follows dark mode. Windows draws a <see cref="ComboBoxStyle.DropDownList"/> in the light theme
    /// whatever the app's colour mode (seen 2026-11-24, .NET 10.0.103); the flat style paints it in the form's colours.
    /// </summary>
    public static T FollowColorMode<T>(T box) where T : ComboBox
    {
        if (Dark) box.FlatStyle = FlatStyle.Flat;
        return box;
    }

    /// <summary>
    /// A tab page whose rows sit on the page's own colour. The visual-style body is the light theme's even in dark mode, and
    /// rows narrower or shorter than the page left it showing round them; in light mode it stays, as Windows draws it.
    /// </summary>
    public static void FollowColorMode(TabPage page) => page.UseVisualStyleBackColor = !Dark;

    /// <summary>A colour <paramref name="amount"/> of the way from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
        (int)(from.R + (to.R - from.R) * amount),
        (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));
}
