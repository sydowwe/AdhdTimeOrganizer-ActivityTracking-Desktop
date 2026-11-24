using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Serilog;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>
/// Sign-in through the browser (<see cref="BrowserSignInFlow"/>), which works for every account — one created with Google
/// has no password to type here. Email and password, then an authenticator or recovery code for an account with 2FA,
/// stay behind "Use a password instead" (decided 2026-10-19).
/// </summary>
public sealed class LoginForm : Form
{
    /// <summary>The column's width at 96 DPI and the default font; <see cref="AutoScaleMode.Font"/> scales it with both.</summary>
    private const int ContentWidth = 290;

    private readonly ApiClient _apiClient;
    private readonly BrowserSignInFlow _browserSignIn;
    private readonly Button _browserButton;
    private readonly LinkLabel _passwordLink;
    private readonly TableLayoutPanel _passwordPanel;
    private readonly TextBox _emailBox;
    private readonly TextBox _passwordBox;
    private readonly Label _codeLabel;
    private readonly TextBox _codeBox;
    private readonly Button _loginButton;
    private readonly Label _statusLabel;

    private string? _pendingAuthToken;
    private CancellationTokenSource? _browserWait;

    public LoginForm(ApiClient apiClient, AppConfig config)
    {
        _apiClient = apiClient;
        _browserSignIn = new BrowserSignInFlow(apiClient, config);

        // Laid out by panels and sized by its content (review L11: raw pixel positions didn't grow with the font at 150 %).
        // The few widths left are at 96 DPI and the default font, as a designer file writes them, and scaled to the real font
        // once the layout resumes — and again when the form moves to a screen with another scaling.
        SuspendLayout();
        AutoScaleDimensions = new SizeF(7F, 15F);
        AutoScaleMode = AutoScaleMode.Font;
        Text = $"{AppName.Short} - Login";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(17, 12, 17, 12);

        var layout = Column();

        layout.Controls.Add(new Label
        {
            Text = "Sign in with your account in the browser — Google sign-in and two-factor authentication work there.",
            AutoSize = true,
            MaximumSize = new Size(ContentWidth, 0),
            Margin = new Padding(3, 3, 3, 12)
        });

        _browserButton = new Button
        {
            Text = "Sign in with the &browser",
            AutoSize = true,
            MinimumSize = new Size(ContentWidth, 34),
            Margin = new Padding(3, 3, 3, 9)
        };
        _browserButton.Click += OnBrowserClicked;
        layout.Controls.Add(_browserButton);

        _passwordLink = new LinkLabel { Text = "&Use a password instead", AutoSize = true, Margin = new Padding(3, 3, 3, 9) };
        _passwordLink.LinkClicked += (_, _) => ShowPasswordSignIn();
        layout.Controls.Add(_passwordLink);

        // Each label just before its box in the tab order, so its mnemonic moves to the box; the box is named after it.
        _passwordPanel = Column();
        _passwordPanel.Visible = false;
        _passwordPanel.Margin = Padding.Empty;
        _emailBox = Field(_passwordPanel, "&Email:", out _);
        _passwordBox = Field(_passwordPanel, "&Password:", out _);
        _passwordBox.UseSystemPasswordChar = true;
        _codeBox = Field(_passwordPanel, "Authenticator or recovery &code:", out _codeLabel);
        _codeLabel.Visible = false;
        _codeBox.Visible = false;

        _loginButton = new Button
        {
            Text = "&Login",
            AutoSize = true,
            MinimumSize = new Size(ContentWidth, 30),
            Margin = new Padding(3, 9, 3, 3)
        };
        _loginButton.Click += OnLoginClicked;
        _passwordPanel.Controls.Add(_loginButton);
        layout.Controls.Add(_passwordPanel);

        _statusLabel = new Label { Text = "", AutoSize = true, MaximumSize = new Size(ContentWidth, 0), Margin = new Padding(3, 9, 3, 3) };
        layout.Controls.Add(_statusLabel);

        Controls.Add(layout);

        AcceptButton = _browserButton;
        FormClosing += (_, _) => _browserWait?.Cancel();

        ResumeLayout(false);
        PerformLayout();
    }

    private static TableLayoutPanel Column()
    {
        var column = new TableLayoutPanel
        {
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return column;
    }

    private static TextBox Field(TableLayoutPanel column, string label, out Label labelControl)
    {
        labelControl = new Label { Text = label, AutoSize = true, Margin = new Padding(3, 6, 3, 0) };
        var box = new TextBox { Width = ContentWidth, AccessibleName = FormAccessibility.NameOf(label) };
        column.Controls.Add(labelControl);
        column.Controls.Add(box);
        return box;
    }

    /// <summary>The form grows by itself: it is sized by its content.</summary>
    private void ShowPasswordSignIn()
    {
        _passwordLink.Visible = false;
        _passwordPanel.Visible = true;
        AcceptButton = _loginButton;
        _emailBox.Focus();
    }

    private async void OnBrowserClicked(object? sender, EventArgs e)
    {
        // The same button cancels a sign-in the browser has not answered yet.
        if (_browserWait is { } running)
        {
            running.Cancel();
            return;
        }

        using var wait = new CancellationTokenSource();
        _browserWait = wait;
        _browserButton.Text = "Cancel";
        _loginButton.Enabled = false;
        ShowStatus("Finish signing in in the browser that just opened…");

        LoginOutcome? outcome = null;
        try
        {
            outcome = await _browserSignIn.RunAsync(wait.Token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled here, or the form is closing.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Browser sign-in failed");
            outcome = new LoginOutcome(LoginStatus.Failed, Message: BrowserSignIn.DescribeFailure(ex));
        }
        finally
        {
            _browserWait = null;
        }

        // Closed while the browser was still out: nothing left to report to. An exchange that succeeded anyway has saved its
        // session, and the tray starts tracking on ApiClient.SignedIn.
        if (IsDisposed || !Visible)
            return;

        _browserButton.Text = "Sign in with the &browser";
        _loginButton.Enabled = true;

        switch (outcome?.Status)
        {
            case LoginStatus.SignedIn:
                DialogResult = DialogResult.OK;
                Close();
                return;
            case null:
                ShowStatus("");
                break;
            default:
                ShowStatus(outcome.Message ?? "Login failed.", isError: true);
                break;
        }

        // The browser had the focus; bring the form back to say how it went.
        Activate();
    }

    private async void OnLoginClicked(object? sender, EventArgs e)
    {
        _loginButton.Enabled = false;
        _browserButton.Enabled = false;
        ShowStatus("Logging in...");

        var outcome = _pendingAuthToken is null
            ? await _apiClient.LoginAsync(_emailBox.Text.Trim(), _passwordBox.Text)
            : await _apiClient.CompleteTwoFactorAsync(_pendingAuthToken, _codeBox.Text.Trim());

        // Closed while the request was out: nothing left to report to. A sign-in that succeeded anyway has saved its session,
        // and the tray starts tracking on ApiClient.SignedIn.
        if (IsDisposed || !Visible)
            return;

        switch (outcome.Status)
        {
            case LoginStatus.SignedIn:
                DialogResult = DialogResult.OK;
                Close();
                return;

            case LoginStatus.TwoFactorRequired:
                _pendingAuthToken = outcome.PendingAuthToken;
                _emailBox.Enabled = false;
                _passwordBox.Enabled = false;
                _codeLabel.Visible = true;
                _codeBox.Visible = true;
                _codeBox.Focus();
                _loginButton.Text = "&Verify";
                ShowStatus("Enter the code from your authenticator app.");
                break;

            default:
                ShowStatus(outcome.Message ?? "Login failed.", isError: true);
                break;
        }

        _loginButton.Enabled = true;
        _browserButton.Enabled = true;
    }

    /// <summary>Under the form, and said by a screen reader: the focus is elsewhere when it changes.</summary>
    private void ShowStatus(string text, bool isError = false)
    {
        _statusLabel.ForeColor = isError ? FormAccessibility.ErrorColor : SystemColors.GrayText;
        FormAccessibility.Announce(_statusLabel, text);
    }
}
