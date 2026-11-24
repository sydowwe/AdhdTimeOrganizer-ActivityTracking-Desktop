using System.Windows.Forms.Automation;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Native;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>
/// The capture hotkey's box in Settings (prompt 22.4): pressing a chord writes it ("Win+Alt+N"), and typing it still works.
/// A key pressed with Ctrl, Alt or Win is recorded rather than typed — so Ctrl+V records "Ctrl+V", as in any hotkey box;
/// anything else is ordinary text. Settings parses the text on Save, as before.
/// </summary>
/// <remarks>
/// A chord already registered — by another app, or by this tracker as the current hotkey — goes to its owner and never
/// reaches the box. The current one is in the box already; another app's could not be used anyway.
/// </remarks>
internal sealed class HotkeyBox : TextBox
{
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (ChordOf(e.KeyData) is not { } chord)
        {
            base.OnKeyDown(e);
            return;
        }

        Text = chord.ToString();
        SelectionStart = Text.Length;
        // No character typed, no mnemonic or system menu for Alt+key.
        e.Handled = true;
        e.SuppressKeyPress = true;
        AccessibilityObject.RaiseAutomationNotification(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, Text);
    }

    /// <summary>A chord is the box's, not the form's to act on first.</summary>
    protected override bool IsInputKey(Keys keyData) => ChordOf(keyData) is not null || base.IsInputKey(keyData);

    /// <summary>Alt+F4 still closes the form: as a global hotkey it would stop every window on the machine closing by it.</summary>
    private static HotkeyChord? ChordOf(Keys keyData)
    {
        if (keyData == (Keys.Alt | Keys.F4)) return null;

        var modifiers = HotkeyModifiers.None;
        if (keyData.HasFlag(Keys.Control)) modifiers |= HotkeyModifiers.Ctrl;
        if (keyData.HasFlag(Keys.Alt)) modifiers |= HotkeyModifiers.Alt;
        if (keyData.HasFlag(Keys.Shift)) modifiers |= HotkeyModifiers.Shift;
        if (Win32.IsWinKeyDown()) modifiers |= HotkeyModifiers.Win;
        return HotkeyChord.FromKeys(modifiers, (uint)(keyData & Keys.KeyCode));
    }
}
