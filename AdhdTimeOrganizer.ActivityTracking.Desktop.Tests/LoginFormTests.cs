using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;
using static AdhdTimeOrganizer.ActivityTracking.Desktop.Tests.FormAccessibilityTests;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The sign-in form on layout panels (prompt 22.3, review L11). Built, never shown: how it looks at 150 % is checked by eye.
/// </summary>
public class LoginFormTests
{
    [Fact]
    public void TheBoxes_AreNamedAfterTheirLabels_AndThePasswordIsMasked()
    {
        using var form = Build();

        var boxes = Descendants(form).OfType<TextBox>().ToList();

        Assert.Equal(["Email", "Password", "Authenticator or recovery code"], boxes.Select(b => b.AccessibleName));
        Assert.True(boxes[1].UseSystemPasswordChar);
        var keys = Descendants(form).Select(c => Mnemonic(c.Text)).OfType<char>().ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    /// <summary>Nothing is placed by hand: every control sits in a layout panel, which follows the font.</summary>
    [Fact]
    public void EveryControl_IsLaidOutByAPanel()
    {
        using var form = Build();

        Assert.IsType<TableLayoutPanel>(Assert.Single(form.Controls.Cast<Control>()));
        Assert.All(Descendants(form).Where(c => c.Parent != form), c => Assert.IsType<TableLayoutPanel>(c.Parent));
        Assert.Equal(AutoScaleMode.Font, form.AutoScaleMode);
    }

    private static LoginForm Build()
    {
        var config = new AppConfig { FilePath = TempConfigPath() };
        var api = new ApiClient(config, new NeverSends());
        var form = new LoginForm(api, config);
        form.Disposed += (_, _) => api.Dispose();
        return form;
    }

    private sealed class NeverSends : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The form must not send anything while it is only built.");
    }
}
