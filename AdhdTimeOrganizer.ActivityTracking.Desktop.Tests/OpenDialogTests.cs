using AdhdTimeOrganizer.ActivityTracking.Desktop;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// Review L12, seen on the PC (prompt 21): with Settings open the tray opened a second Settings, Privacy on top and a second
/// sign-in form, and Exit closed the app under them. The owner's rule: the same dialog comes to the front; another one closes
/// the open one and opens.
/// </summary>
public class OpenDialogTests
{
    private readonly List<Action> _posted = [];
    private readonly List<Form> _broughtForward = [];

    private OpenDialog NewDialog() => new(_posted.Add);

    private bool BringToFront(Form form)
    {
        _broughtForward.Add(form);
        return true;
    }

    [Fact]
    public void WithNothingOpen_TheCallerGoesAhead()
    {
        var dialog = NewDialog();

        Assert.False(dialog.Defer(TrayDialog.Settings, () => Assert.Fail("not deferred"), BringToFront));
        Assert.False(dialog.Defer(null, () => Assert.Fail("not deferred"), BringToFront));
        Assert.Empty(_broughtForward);
    }

    [Fact]
    public void AskingForTheOpenDialog_BringsItForward_AndOpensNoSecond()
    {
        var dialog = NewDialog();
        using var settings = new Form();

        dialog.Show(TrayDialog.Settings, settings, _ =>
        {
            Assert.True(dialog.Defer(TrayDialog.Settings, () => Assert.Fail("nothing to do later"), BringToFront));
            Assert.Throws<InvalidOperationException>(() => dialog.Show(TrayDialog.Settings, new Form(), _ => DialogResult.OK));
            Assert.Equal(DialogResult.None, settings.DialogResult); // not closed
            return DialogResult.OK;
        });

        Assert.Equal([settings], _broughtForward);
        Assert.Empty(_posted);
        Assert.False(dialog.IsOpen);
    }

    [Fact]
    public void AskingForAnother_ClosesTheOpenOne_AndOpensItOnceThatHasReturned()
    {
        var dialog = NewDialog();
        using var settings = new Form();
        var privacyOpened = 0;

        var result = dialog.Show(TrayDialog.Settings, settings, _ =>
        {
            Assert.True(dialog.Defer(TrayDialog.Privacy, () => privacyOpened++, BringToFront));
            Assert.Equal(DialogResult.Cancel, settings.DialogResult); // what ends its modal loop
            Assert.Empty(_posted);                                    // not inside it
            return settings.DialogResult;
        });

        Assert.Equal(DialogResult.Cancel, result);
        Assert.Empty(_broughtForward);
        var then = Assert.Single(_posted);
        Assert.Equal(0, privacyOpened);
        then();
        Assert.Equal(1, privacyOpened);
    }

    /// <summary>Sign out, Exit and Restart to update ask with no dialog of their own: the open one always closes first.</summary>
    [Fact]
    public void ExitUnderAnOpenDialog_ClosesItFirst_AndOnlyTheLatestRequestRuns()
    {
        var dialog = NewDialog();
        using var login = new Form();
        var ran = new List<string>();

        dialog.Show(TrayDialog.SignIn, login, _ =>
        {
            Assert.True(dialog.Defer(TrayDialog.Settings, () => ran.Add("settings"), BringToFront));
            Assert.True(dialog.Defer(null, () => ran.Add("exit"), BringToFront));
            return DialogResult.Cancel;
        });

        Assert.Single(_posted).Invoke();
        Assert.Equal(["exit"], ran);
    }

    [Fact]
    public void ADialogThatThrows_IsNoLongerOpen()
    {
        var dialog = NewDialog();
        using var login = new Form();

        Assert.Throws<InvalidOperationException>(() =>
            dialog.Show(TrayDialog.SignIn, login, _ => throw new InvalidOperationException("boom")));

        Assert.False(dialog.IsOpen);
    }

    [Fact]
    public void TheTrayDialogs_AreToldApart()
    {
        using var privacy = new PrivacyForm(new AppConfig { FilePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json") });

        Assert.Equal(TrayDialog.Privacy, OpenDialog.KindOf(privacy));
        Assert.Null(OpenDialog.KindOf(new Form()));
    }

    /// <summary>The form on top is the one to bring forward: one it opened (Settings' Privacy) disables it while shown.</summary>
    [Fact]
    [Trait("Needs", "Desktop")] // shows a window, off-screen
    public void TheFront_IsTheNewestVisibleFormItOwns()
    {
        using var settings = new Form();
        using var privacy = new Form
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), ShowInTaskbar = false
        };
        settings.AddOwnedForm(privacy);

        Assert.Same(settings, OpenDialog.Front(settings)); // owned but not shown

        privacy.Visible = true;
        try
        {
            Assert.Same(privacy, OpenDialog.Front(settings));
        }
        finally
        {
            privacy.Visible = false;
        }
    }
}
