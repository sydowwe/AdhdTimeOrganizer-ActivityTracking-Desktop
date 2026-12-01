using System.Globalization;
using System.Net;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <summary>What the local privacy rules make of the window in front: recorded as it is, with its title hidden, or not at all.</summary>
public enum LocalVerdict { Recorded, TitleHidden, NotRecorded }

/// <summary>
/// The window in front as the tracker would upload it (prompt 29): process, product, and the title <b>after</b> normalization and
/// the local privacy rules — the title the server stores, so a rule on it matches.
/// </summary>
/// <param name="WindowTitle">What the heartbeat would carry; user-authored, never logged.</param>
public sealed record WindowInFront(string ProcessName, string ProductName, string WindowTitle, LocalVerdict Verdict)
{
    /// <summary>The app's name as the user knows it: the product, or the process when there is none.</summary>
    public string AppName => string.IsNullOrWhiteSpace(ProductName) ? ProcessName : ProductName.Trim();
}

public enum MapOfferKind
{
    /// <summary>The server has not answered yet, or could not be reached: the item says "This is…" and the picker waits.</summary>
    Unknown,
    /// <summary>A server from before the route: no item.</summary>
    NotSupported,
    /// <summary>A local ignore rule (or a dropped private window): nothing leaves the PC, so nothing to map.</summary>
    NotRecorded,
    /// <summary>A server ignore rule wins: ignoring is the Privacy form's and the web's, not this menu's.</summary>
    Ignored,
    /// <summary>Already mapped; says to what.</summary>
    Mapped,
    /// <summary>An app: one rule for its process.</summary>
    AppRule,
    /// <summary>A browser page: the site (Contains) or this page (Exact).</summary>
    PageRule,
    /// <summary>A browser page whose title a local rule hides: a browser gets no process rule, and the hidden title names no page.</summary>
    HiddenPage
}

/// <param name="MappedTo">For <see cref="MapOfferKind.Mapped"/>: the activity, or "role · category". User-authored.</param>
/// <param name="SiteName">For <see cref="MapOfferKind.PageRule"/>: the server's site name, or null when the title has none.</param>
/// <param name="IsBrowser">The server called the process a browser: its windows are pages.</param>
public sealed record MapOffer(MapOfferKind Kind, WindowInFront Window, string? MappedTo = null, string? SiteName = null, bool IsBrowser = false);

/// <summary>For a browser page: every page of the site, or only this one.</summary>
public enum PageScope { Site, ThisPage }

public enum MapWindowResult
{
    Mapped,
    /// <summary>409: a rule with this pattern exists — another device or the web got there first, or a switched-off one waits.</summary>
    AlreadyMapped,
    /// <summary>404: the activity is gone (deleted, archived) since the list was read. The lookup answered, so the route exists.</summary>
    ActivityGone,
    /// <summary>400: the server would not take the shape — this build and the server disagree.</summary>
    Refused,
    /// <summary>Offline, signed out, a 5xx: nothing was written; try again.</summary>
    Failed
}

/// <summary>
/// "This is… Thesis" (prompt 29, ideas B3): map the window in front to an activity in the moment, instead of reconstructing
/// "Google Chrome, 1 h 10" at the evening review. <b>Pure</b>: what is offered, the request, the tray's line, the picker's order
/// and what each answer means — no Win32, no HTTP, no forms.
/// </summary>
/// <remarks>
/// <para>
/// <b>The server decides what the window maps to.</b> The tracker's port of the matcher only decides what is dropped before
/// upload, and its rules carry no target; so <c>POST …/desktop/window</c> resolves the window with the server's own matcher and
/// this only reads the answer. The heartbeat's <c>resolution</c> can't stand in: it is per minute and per target, not per window.
/// </para>
/// <para>
/// <b>The two shapes are the web review page's</b>, checked again by the server: an app is its process exactly; a browser page is
/// its process plus a title — <c>Contains</c> the site name by default, or <c>Exact</c> for only this page (decided 2026-12-01).
/// No Ignore here (a privacy act: the Privacy form or the web), no backfill (a rule maps time from now on, like the review page).
/// </para>
/// </remarks>
public static class MapWindow
{
    public const string Contains = "Contains";
    public const string Exact = "Exact";

    /// <summary>
    /// The window as it would be uploaded. <paramref name="titleAfterPrivacy"/> is <c>PrivacyFilter.Apply</c>'s answer: null is
    /// "not recorded", the private title is "title hidden". A blank title is sent as the app's name (<c>ActivityRecorder</c>), so
    /// it is looked up as that.
    /// </summary>
    public static WindowInFront Describe(string processName, string? productName, string? titleAfterPrivacy)
    {
        var product = productName ?? "";
        if (titleAfterPrivacy is null)
            return new WindowInFront(processName, product, "", LocalVerdict.NotRecorded);

        var verdict = titleAfterPrivacy == PrivacyFilter.PrivateTitle(processName, productName) ? LocalVerdict.TitleHidden : LocalVerdict.Recorded;
        var title = string.IsNullOrWhiteSpace(titleAfterPrivacy) ? (string.IsNullOrWhiteSpace(productName) ? processName : productName) : titleAfterPrivacy;
        return new WindowInFront(processName, product, title, verdict);
    }

    /// <summary>Whether the server need be asked at all: a window nothing is recorded of has nothing to map.</summary>
    public static bool NeedsLookup(WindowInFront window) => window.Verdict != LocalVerdict.NotRecorded;

    /// <summary>What "This is…" offers for <paramref name="window"/>, given the server's answer (null: not asked or no answer yet).</summary>
    public static MapOffer Decide(WindowInFront window, TrackerRead<WindowLookup>? lookup)
    {
        if (window.Verdict == LocalVerdict.NotRecorded) return new MapOffer(MapOfferKind.NotRecorded, window);
        if (lookup is null) return new MapOffer(MapOfferKind.Unknown, window);
        if (lookup.Status == CoverageFetch.NotSupported) return new MapOffer(MapOfferKind.NotSupported, window);
        if (lookup.Value is not { } answer) return new MapOffer(MapOfferKind.Unknown, window);

        var browser = answer.IsBrowser;
        if (answer.Target == "Ignored") return new MapOffer(MapOfferKind.Ignored, window, IsBrowser: browser);
        if (answer.Target is not null) return new MapOffer(MapOfferKind.Mapped, window, MappedTo: answer.MappedTo, IsBrowser: browser);

        if (!browser) return new MapOffer(MapOfferKind.AppRule, window);
        return window.Verdict == LocalVerdict.TitleHidden
            ? new MapOffer(MapOfferKind.HiddenPage, window, IsBrowser: true)
            : new MapOffer(MapOfferKind.PageRule, window, SiteName: string.IsNullOrWhiteSpace(answer.SiteName) ? null : answer.SiteName.Trim(),
                IsBrowser: true);
    }

    /// <summary>Whether the offer is a rule the picker can write.</summary>
    public static bool CanMap(MapOffer offer) => offer.Kind is MapOfferKind.AppRule or MapOfferKind.PageRule;

    /// <summary>
    /// The rule for the offer, or null when there is none to write. A page with no site name is only ever "this page", whatever
    /// <paramref name="scope"/> says.
    /// </summary>
    public static MapWindowRequest? Request(MapOffer offer, PageScope scope, long activityId) => offer.Kind switch
    {
        MapOfferKind.AppRule => new MapWindowRequest(offer.Window.ProcessName, null, null, activityId),
        MapOfferKind.PageRule when scope == PageScope.Site && offer.SiteName is { } site =>
            new MapWindowRequest(offer.Window.ProcessName, site, Contains, activityId),
        MapOfferKind.PageRule => new MapWindowRequest(offer.Window.ProcessName, offer.Window.WindowTitle, Exact, activityId),
        _ => null
    };

    /// <summary>The scope the picker starts on: the site when the title names one (decided 2026-12-01), else this page.</summary>
    public static PageScope DefaultScope(MapOffer offer) => offer.SiteName is null ? PageScope.ThisPage : PageScope.Site;

    /// <summary>What the rule covers, in words: "Word", "Chrome · Gmail", "Chrome · this page".</summary>
    public static string Subject(MapOffer offer, PageScope scope) => offer switch
    {
        { Kind: MapOfferKind.PageRule, SiteName: { } site } when scope == PageScope.Site => $"{offer.Window.AppName} · {site}",
        { IsBrowser: true } => $"{offer.Window.AppName} · this page",
        _ => offer.Window.AppName
    };

    /// <summary>"Chrome · Gmail → Thesis": the tray's word once the rule is written.</summary>
    public static string Confirmation(MapOffer offer, PageScope scope, string mappedTo) => $"{Subject(offer, scope)} → {mappedTo}";

    /// <summary>The tray item's text for an offer, or null to hide the item.</summary>
    /// <remarks>
    /// Hidden where there is nothing to do — not recorded, ignored, a hidden browser page, an older server; "This is…" while the
    /// server's answer is out; what it is mapped to, greyed, once it is mapped. Names the app, never the title: the menu is on screen.
    /// </remarks>
    public static string? TrayItemText(MapOffer? offer) => offer?.Kind switch
    {
        null => "This is…",
        MapOfferKind.Unknown => "This is…",
        MapOfferKind.AppRule or MapOfferKind.PageRule => $"This is… ({offer.Window.AppName})",
        MapOfferKind.Mapped => $"{Subject(offer, PageScope.ThisPage)} → {offer.MappedTo ?? "mapped"}",
        _ => null
    };

    /// <summary>Whether the item can be pressed: everything it shows but "already mapped".</summary>
    public static bool TrayItemEnabled(MapOffer? offer) => offer?.Kind is not MapOfferKind.Mapped;

    /// <summary>What the picker says when there is nothing to pick — or null when there is.</summary>
    public static string? Explain(MapOffer offer) => offer.Kind switch
    {
        MapOfferKind.Unknown => "The server can't be reached, so this window can't be mapped now. Try again in a moment.",
        MapOfferKind.NotSupported => "The server is too old to map a window from here. Map it in the web app's review.",
        MapOfferKind.NotRecorded => "A Privacy rule keeps this window off the record, so there is nothing to map.",
        MapOfferKind.Ignored => "An ignore rule on the server covers this window. Change it in the web app's rules if you want it tracked.",
        MapOfferKind.Mapped => $"Already mapped: {Subject(offer, PageScope.ThisPage)} → {offer.MappedTo ?? "a rule"}.",
        MapOfferKind.HiddenPage => "A Privacy rule hides this page's title, and a browser is mapped page by page, so there is nothing to map it by.",
        _ => null
    };

    /// <summary>What each answer to the write means.</summary>
    public static MapWindowResult Classify(HttpStatusCode statusCode) => (int)statusCode switch
    {
        >= 200 and < 300 => MapWindowResult.Mapped,
        409 => MapWindowResult.AlreadyMapped,
        404 => MapWindowResult.ActivityGone,
        400 or 422 => MapWindowResult.Refused,
        _ => MapWindowResult.Failed
    };

    /// <summary>The picker's line for a write that didn't happen.</summary>
    public static string DescribeFailure(MapWindowResult result) => result switch
    {
        MapWindowResult.AlreadyMapped => "A rule for this already exists (perhaps switched off). See the web app's rules.",
        MapWindowResult.ActivityGone => "That activity no longer exists. Pick another.",
        MapWindowResult.Refused => "The server would not take this rule. Map it in the web app instead.",
        _ => "Couldn't reach the server. Nothing was saved; try again."
    };

    /// <summary>
    /// The picker's list: <paramref name="suggested"/> first, in their order and once each (only ids the user still has), then the
    /// rest as the server sent them, by name.
    /// </summary>
    public static List<TrackerActivity> Ordered(IReadOnlyList<TrackerActivity> all, IEnumerable<long> suggested)
    {
        var byId = all.GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First());
        var first = suggested.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        var firstIds = first.Select(a => a.Id).ToHashSet();
        return [.. first, .. all.Where(a => !firstIds.Contains(a.Id))];
    }

    /// <summary>
    /// What to suggest, most likely first: the activity of a planned block covering now, then today's busiest activities on this
    /// PC (the today breakdown's <c>activity:&lt;id&gt;</c> keys), then the away answers picked in Settings.
    /// </summary>
    public static IEnumerable<long> Suggested(IEnumerable<long> plannedNow, IEnumerable<string> todayKeys, IEnumerable<long> awayAnswers)
    {
        foreach (var id in plannedNow) yield return id;
        foreach (var key in todayKeys)
            if (key.StartsWith("activity:", StringComparison.Ordinal)
                && long.TryParse(key.AsSpan("activity:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                yield return id;
        foreach (var id in awayAnswers) yield return id;
    }

    /// <summary>The picker's search: every word of <paramref name="query"/> in the name, case and accents aside ("uloha" finds "Úloha").</summary>
    public static List<TrackerActivity> Filter(IReadOnlyList<TrackerActivity> ordered, string? query)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [.. ordered];

        var compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        return ordered.Where(a => words.All(w => compare.IndexOf(a.Name, w, options) >= 0)).ToList();
    }
}
