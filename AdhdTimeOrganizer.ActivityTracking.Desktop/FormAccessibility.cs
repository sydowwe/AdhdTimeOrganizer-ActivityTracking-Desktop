using System.Windows.Forms.Automation;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>What the forms share so a screen reader and the keyboard get them right (prompt 22, review L17).</summary>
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
}
