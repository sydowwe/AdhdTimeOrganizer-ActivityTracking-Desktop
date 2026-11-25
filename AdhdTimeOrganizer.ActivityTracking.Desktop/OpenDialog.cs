namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>The tray's modal dialogs, told apart so asking for the open one again is not asking for another.</summary>
internal enum TrayDialog { SignIn, Settings, Privacy }

/// <summary>
/// The one dialog the tray has open — sign-in, Settings or Privacy (review L12). Each is modal, but the tray's menu is not a
/// window a modal dialog disables: a second Settings or sign-in form opened over the first (two Settings saving over each
/// other, two browser sign-ins in flight), and Exit closed the app under an open one. So, while one is open (owner's choice,
/// prompt 21):
/// <list type="bullet">
/// <item>asking for <b>the same</b> dialog brings it — or the dialog it opened, Settings' Privacy — to the front;</item>
/// <item>asking for <b>another</b> one, or for Sign out, Exit or Restart to update, closes the open one as cancelled (unsaved
/// changes in it go) and does what was asked once its <c>ShowDialog</c> has returned — never inside it, where a second modal
/// loop or the exit would run on top of a form still closing.</item>
/// </list>
/// </summary>
internal sealed class OpenDialog(Action<Action> post)
{
    private Form? _open;
    private TrayDialog _openKind;
    private Action? _then;

    public bool IsOpen => _open is { IsDisposed: false };

    /// <summary>
    /// Shows <paramref name="dialog"/> as the open one and answers how it closed. <paramref name="show"/> is its
    /// <c>ShowDialog</c>; tests pass their own. The caller asks <see cref="Defer"/> first.
    /// </summary>
    public DialogResult Show(TrayDialog kind, Form dialog, Func<Form, DialogResult> show)
    {
        if (IsOpen) throw new InvalidOperationException("A tray dialog is already open: ask Defer first.");

        _open = dialog;
        _openKind = kind;
        try
        {
            return show(dialog);
        }
        finally
        {
            _open = null;
            // Posted, so the caller's own "closed" handling (a cancelled Settings returns early) runs first.
            if (_then is { } then)
            {
                _then = null;
                post(then);
            }
        }
    }

    /// <summary>
    /// What a request does while a dialog is open. False when none is: the caller goes ahead. True when the caller must stop:
    /// the open dialog is <paramref name="kind"/> and was brought to the front, or it is another (or <paramref name="kind"/> is
    /// null — Sign out, Exit) and is closing, with <paramref name="then"/> to run once it has. A later request replaces an
    /// earlier one still waiting.
    /// </summary>
    public bool Defer(TrayDialog? kind, Action then, Func<Form, bool> bringToFront)
    {
        if (_open is not { IsDisposed: false } open) return false;

        // Settings' own Privacy on top counts as Privacy being open.
        var front = Front(open);
        if (kind is { } asked && (asked == _openKind || asked == KindOf(front)))
        {
            if (front.WindowState == FormWindowState.Minimized) front.WindowState = FormWindowState.Normal;
            bringToFront(front);
            return true;
        }

        _then = then;
        Cancel(open);
        return true;
    }

    internal static TrayDialog? KindOf(Form form) => form switch
    {
        LoginForm => TrayDialog.SignIn,
        SettingsForm => TrayDialog.Settings,
        PrivacyForm => TrayDialog.Privacy,
        _ => null
    };

    /// <summary>The dialog on top: the newest visible form <paramref name="open"/> owns, followed down; else itself.</summary>
    internal static Form Front(Form open) =>
        open.OwnedForms.LastOrDefault(f => f is { Visible: true, IsDisposed: false }) is { } owned ? Front(owned) : open;

    /// <summary>Closes a modal dialog and any it opened, innermost first: each modal loop ends as its own form's result is set.</summary>
    private static void Cancel(Form dialog)
    {
        foreach (var owned in dialog.OwnedForms.Where(f => f is { Visible: true, IsDisposed: false, Modal: true }).Reverse())
            Cancel(owned);
        dialog.DialogResult = DialogResult.Cancel;
    }
}
