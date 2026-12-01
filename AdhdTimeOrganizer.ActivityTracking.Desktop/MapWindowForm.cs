using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Native;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>
/// "This is…" (prompt 29): the window in front, mapped to an activity in one pick. Opened by the tray's item and its optional
/// hotkey. Shows what the window is ("Chrome · Inbox – Gmail"), for a browser page whether the rule is for the site or only this
/// page, and a searchable list of activities, the likely ones first. Enter maps, Esc cancels.
/// </summary>
/// <remarks>
/// <para>
/// Every decision is <see cref="MapWindow"/>'s; this only lays it out and calls the two delegates. What it shows when there is
/// nothing to map (already mapped, ignored, kept off the record) is <see cref="MapWindow.Explain"/>.
/// </para>
/// <para>
/// A tool window of the tracker's own, so the poll loop credits the window before it, the one being mapped (review L16): mapping
/// it is neither a switch nor time of its own. The title is shown, never logged.
/// </para>
/// </remarks>
public sealed class MapWindowForm : Form
{
    private readonly WindowInFront _window;
    private readonly nint _returnTo;
    private readonly Func<WindowInFront, CancellationToken, Task<TrackerRead<WindowLookup>>> _lookUp;
    private readonly Func<CancellationToken, Task<TrackerRead<TrackerActivities>>> _loadActivities;
    private readonly Func<MapWindowRequest, CancellationToken, Task<(MapWindowResult, WindowMapped?)>> _map;
    private readonly Func<IEnumerable<long>> _suggested;
    private readonly Action<string> _onMapped;
    private readonly CancellationTokenSource _closing = new();

    private readonly Label _explainLabel;
    private readonly RadioButton _siteButton;
    private readonly RadioButton _pageButton;
    private readonly TextBox _searchBox;
    private readonly ListBox _list;
    private readonly Label _errorLabel;
    private readonly Button _mapButton;

    private MapOffer? _offer;
    private List<TrackerActivity> _ordered = [];
    private bool _busy;

    /// <param name="window">The window, as it would be uploaded (<see cref="ActivityTrackerService.DescribeForMapping"/>).</param>
    /// <param name="returnTo">The window to give the keyboard back to; zero leaves it to Windows.</param>
    /// <param name="suggested">The activity ids to list first (<see cref="MapWindow.Suggested"/>), read when the list arrives.</param>
    /// <param name="onMapped">"Chrome · Gmail → Thesis", once the rule is written; the tray says it and refreshes the rules.</param>
    public MapWindowForm(
        WindowInFront window,
        nint returnTo,
        Func<WindowInFront, CancellationToken, Task<TrackerRead<WindowLookup>>> lookUp,
        Func<CancellationToken, Task<TrackerRead<TrackerActivities>>> loadActivities,
        Func<MapWindowRequest, CancellationToken, Task<(MapWindowResult, WindowMapped?)>> map,
        Func<IEnumerable<long>> suggested,
        Action<string> onMapped)
    {
        _window = window;
        _returnTo = returnTo;
        _lookUp = lookUp;
        _loadActivities = loadActivities;
        _map = map;
        _suggested = suggested;
        _onMapped = onMapped;

        Text = $"This is… — {AppName.Short}";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };

        var what = window.Verdict == LocalVerdict.Recorded ? $"{window.AppName} · {window.WindowTitle}" : window.AppName;
        layout.Controls.Add(new Label { Text = what, AutoSize = true, MaximumSize = new Size(440, 0), UseMnemonic = false });

        _explainLabel = new Label
        {
            Text = "Asking the server what this window is…", AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = SystemColors.GrayText
        };
        layout.Controls.Add(_explainLabel);

        var scope = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Visible = false };
        _siteButton = new RadioButton { AutoSize = true, UseMnemonic = false };
        _pageButton = new RadioButton { Text = "Only this page", AutoSize = true };
        scope.Controls.Add(_siteButton);
        scope.Controls.Add(_pageButton);
        layout.Controls.Add(scope);

        layout.Controls.Add(new Label { Text = "&Search activities:", AutoSize = true });
        _searchBox = new TextBox { Width = 440, AccessibleName = "Search activities", Enabled = false };
        _searchBox.TextChanged += (_, _) => FillList();
        _searchBox.KeyDown += OnSearchKeyDown;
        layout.Controls.Add(_searchBox);

        _list = new ListBox { Width = 440, Height = 200, DisplayMember = nameof(TrackerActivity.Name), AccessibleName = "Activities", Enabled = false };
        _list.DoubleClick += async (_, _) => await MapAsync();
        layout.Controls.Add(_list);

        _errorLabel = new Label { AutoSize = true, MaximumSize = new Size(440, 0), ForeColor = FormAccessibility.ErrorColor };
        layout.Controls.Add(_errorLabel);

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Width = 440, WrapContents = false };
        var cancel = new Button { Text = "Cancel", AutoSize = true };
        cancel.Click += (_, _) => Finish();
        _mapButton = new Button { Text = "&Map", AutoSize = true, Enabled = false };
        _mapButton.Click += async (_, _) => await MapAsync();
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(_mapButton);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        CancelButton = cancel;

        _scopePanel = scope;
    }

    private readonly FlowLayoutPanel _scopePanel;

    /// <summary>Back to the front: the hotkey or the tray item pressed again while it is open.</summary>
    public void Reactivate()
    {
        Win32.BringToFront(Handle);
        (_searchBox.Enabled ? _searchBox : (Control)this).Focus();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + area.Height / 4);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Reactivate();

        try
        {
            var lookup = MapWindow.NeedsLookup(_window) ? await _lookUp(_window, _closing.Token) : null;
            if (IsDisposed) return;
            _offer = MapWindow.Decide(_window, lookup);
            if (!MapWindow.CanMap(_offer))
            {
                FormAccessibility.Announce(_explainLabel, MapWindow.Explain(_offer) ?? "");
                return;
            }

            if (_offer.Kind == MapOfferKind.PageRule)
            {
                _siteButton.Text = _offer.SiteName is { } site ? $"Every {site} page" : "";
                _siteButton.Visible = _offer.SiteName is not null;
                (MapWindow.DefaultScope(_offer) == PageScope.Site ? _siteButton : _pageButton).Checked = true;
                _scopePanel.Visible = true;
            }

            FormAccessibility.Announce(_explainLabel, $"Which activity is {MapWindow.Subject(_offer, PageScope.ThisPage)}? From now on.");
            var activities = await _loadActivities(_closing.Token);
            if (IsDisposed) return;
            if (activities.Value is not { Activities.Count: > 0 } list)
            {
                FormAccessibility.Announce(_errorLabel, activities.Status == CoverageFetch.Fetched
                    ? "You have no activities yet. Create one in the web app."
                    : "Couldn't load your activities. Try again in a moment.");
                return;
            }

            _ordered = MapWindow.Ordered(list.Activities, _suggested());
            _searchBox.Enabled = _list.Enabled = _mapButton.Enabled = true;
            FillList();
            AcceptButton = _mapButton;
            _searchBox.Focus();
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            // Closed while asking.
        }
    }

    private void FillList()
    {
        var shown = MapWindow.Filter(_ordered, _searchBox.Text);
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var activity in shown) _list.Items.Add(activity);
        _list.EndUpdate();
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
    }

    /// <summary>Up and down move through the list while typing in the search box.</summary>
    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_list.Items.Count == 0 || e.KeyCode is not (Keys.Down or Keys.Up)) return;
        var next = _list.SelectedIndex + (e.KeyCode == Keys.Down ? 1 : -1);
        _list.SelectedIndex = Math.Clamp(next, 0, _list.Items.Count - 1);
        e.Handled = true;
    }

    private async Task MapAsync()
    {
        if (_busy || _offer is null || _list.SelectedItem is not TrackerActivity activity) return;

        var scope = _siteButton.Visible && _siteButton.Checked ? PageScope.Site : PageScope.ThisPage;
        if (MapWindow.Request(_offer, scope, activity.Id) is not { } request) return;

        _busy = true;
        _mapButton.Enabled = false;
        FormAccessibility.Announce(_errorLabel, "");
        try
        {
            var (result, mapped) = await _map(request, _closing.Token);
            if (IsDisposed) return;
            if (result == MapWindowResult.Mapped)
            {
                _onMapped(MapWindow.Confirmation(_offer, scope, mapped?.MappedTo ?? activity.Name));
                Finish();
                return;
            }

            FormAccessibility.Announce(_errorLabel, MapWindow.DescribeFailure(result));
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) _mapButton.Enabled = true;
        }
    }

    /// <summary>The keyboard back to the window that had it, then gone.</summary>
    private void Finish()
    {
        if (_returnTo != nint.Zero && Win32.IsWindow(_returnTo)) Win32.SetForegroundWindow(_returnTo);
        Close();
    }

    /// <remarks>Cancelled, never disposed: a request still in flight reads its token after the form has gone.</remarks>
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closing.Cancel();
        base.OnFormClosed(e);
    }
}
