using System.Net;
using System.Text;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// "This is…" (prompt 29): what is offered for the window in front — unmapped, mapped, a browser, a hidden title, an ignored or
/// unrecorded window — the rule each choice writes, the tray's line, and the two calls. No real network, config or forms.
/// </summary>
public sealed class MapWindowTests : IDisposable
{
    private static readonly WindowInFront Word = MapWindow.Describe("WINWORD", "Microsoft Word", "thesis.docx");
    private static readonly WindowInFront Gmail = MapWindow.Describe("chrome", "Google Chrome", "Inbox - you@example.com - Gmail");

    private static TrackerRead<WindowLookup> Answer(string? target = null, string? mappedTo = null, bool browser = false, string? site = null) =>
        new(CoverageFetch.Fetched, new WindowLookup { Target = target, MappedTo = mappedTo, IsBrowser = browser, SiteName = site });

    // ── What the window is ───────────────────────────────────────────────────

    [Fact]
    public void AWindowThePrivacyRulesKeep_IsRecordedAsItIs()
    {
        Assert.Equal(new WindowInFront("WINWORD", "Microsoft Word", "thesis.docx", LocalVerdict.Recorded), Word);
        Assert.Equal("Microsoft Word", Word.AppName);
    }

    [Fact]
    public void AHiddenTitle_IsTitleHidden_AndAnIgnoredWindow_IsNotRecorded()
    {
        var hidden = MapWindow.Describe("chrome", "Google Chrome", PrivacyFilter.PrivateTitle("chrome", "Google Chrome"));
        var ignored = MapWindow.Describe("KeePass", "KeePass", null);

        Assert.Equal(LocalVerdict.TitleHidden, hidden.Verdict);
        Assert.Equal(LocalVerdict.NotRecorded, ignored.Verdict);
        Assert.False(MapWindow.NeedsLookup(ignored));
    }

    /// <summary>An untitled window is uploaded under its app's name (<c>ActivityRecorder</c>), so it is looked up as that.</summary>
    [Fact]
    public void AnUntitledWindow_IsLookedUpByItsAppsName() =>
        Assert.Equal("Spotify", MapWindow.Describe("Spotify", "Spotify", "").WindowTitle);

    // ── What is offered ──────────────────────────────────────────────────────

    [Fact]
    public void AnUnmappedApp_OffersItsProcess()
    {
        var offer = MapWindow.Decide(Word, Answer());

        Assert.Equal(MapOfferKind.AppRule, offer.Kind);
        Assert.Equal(new MapWindowRequest("WINWORD", null, null, 12), MapWindow.Request(offer, PageScope.Site, 12));
        Assert.Equal("Microsoft Word → Thesis", MapWindow.Confirmation(offer, PageScope.Site, "Thesis"));
    }

    [Fact]
    public void AnUnmappedBrowserPage_OffersItsSite_ByDefault_OrOnlyThisPage()
    {
        var offer = MapWindow.Decide(Gmail, Answer(browser: true, site: "Gmail"));

        Assert.Equal(MapOfferKind.PageRule, offer.Kind);
        Assert.Equal(PageScope.Site, MapWindow.DefaultScope(offer));
        Assert.Equal(new MapWindowRequest("chrome", "Gmail", MapWindow.Contains, 12), MapWindow.Request(offer, PageScope.Site, 12));
        Assert.Equal(new MapWindowRequest("chrome", "Inbox - you@example.com - Gmail", MapWindow.Exact, 12),
            MapWindow.Request(offer, PageScope.ThisPage, 12));
        Assert.Equal("Google Chrome · Gmail → Mail", MapWindow.Confirmation(offer, PageScope.Site, "Mail"));
        Assert.Equal("Google Chrome · this page → Mail", MapWindow.Confirmation(offer, PageScope.ThisPage, "Mail"));
    }

    /// <summary>A browser is never offered its process: with no site in the title, the page is the only rule.</summary>
    [Fact]
    public void ABrowserPageWithNoSite_IsOnlyEverThisPage()
    {
        var offer = MapWindow.Decide(MapWindow.Describe("chrome", "Google Chrome", "localhost:3000"), Answer(browser: true));

        Assert.Equal(PageScope.ThisPage, MapWindow.DefaultScope(offer));
        Assert.Equal(new MapWindowRequest("chrome", "localhost:3000", MapWindow.Exact, 12), MapWindow.Request(offer, PageScope.Site, 12));
    }

    [Fact]
    public void AMappedWindow_SaysToWhat_AndCanNotBeMappedAgain()
    {
        var offer = MapWindow.Decide(Gmail, Answer("Activity", "Mail", browser: true, site: "Gmail"));

        Assert.Equal(MapOfferKind.Mapped, offer.Kind);
        Assert.False(MapWindow.CanMap(offer));
        Assert.Null(MapWindow.Request(offer, PageScope.Site, 12));
        Assert.Equal("Google Chrome · this page → Mail", MapWindow.TrayItemText(offer));
        Assert.False(MapWindow.TrayItemEnabled(offer));
    }

    [Fact]
    public void AnAppMappedByRoleAndCategory_SaysThem() =>
        Assert.Equal("Microsoft Word → Work · Writing", MapWindow.TrayItemText(MapWindow.Decide(Word, Answer("RoleOrCategory", "Work · Writing"))));

    /// <summary>Ignoring is a privacy act, the Privacy form's or the web's: nothing here offers or changes it.</summary>
    [Fact]
    public void AnIgnoredWindow_OffersNothing_AndTheItemHides()
    {
        var offer = MapWindow.Decide(Word, Answer("Ignored"));

        Assert.Equal(MapOfferKind.Ignored, offer.Kind);
        Assert.False(MapWindow.CanMap(offer));
        Assert.Null(MapWindow.TrayItemText(offer));
        Assert.NotNull(MapWindow.Explain(offer));
    }

    [Fact]
    public void AWindowNotRecorded_IsNeverAskedAbout_AndOffersNothing()
    {
        var offer = MapWindow.Decide(MapWindow.Describe("KeePass", "KeePass", null), Answer());

        Assert.Equal(MapOfferKind.NotRecorded, offer.Kind);
        Assert.Null(MapWindow.TrayItemText(offer));
    }

    /// <summary>A hidden title still maps an app by its process; a browser has no process rule, and the title names no page.</summary>
    [Fact]
    public void AHiddenTitle_OffersTheProcessForAnApp_AndNothingForABrowser()
    {
        var app = MapWindow.Describe("WINWORD", "Microsoft Word", PrivacyFilter.PrivateTitle("WINWORD", "Microsoft Word"));
        var page = MapWindow.Describe("chrome", "Google Chrome", PrivacyFilter.PrivateTitle("chrome", "Google Chrome"));

        Assert.Equal(new MapWindowRequest("WINWORD", null, null, 12), MapWindow.Request(MapWindow.Decide(app, Answer()), PageScope.Site, 12));

        var hiddenPage = MapWindow.Decide(page, Answer(browser: true, site: "PRIVATE"));
        Assert.Equal(MapOfferKind.HiddenPage, hiddenPage.Kind);
        Assert.Null(MapWindow.Request(hiddenPage, PageScope.ThisPage, 12));
        Assert.Null(MapWindow.TrayItemText(hiddenPage));
    }

    [Fact]
    public void NoAnswerYet_SaysThisIs_AndAnOldServer_HidesTheItem()
    {
        Assert.Equal("This is…", MapWindow.TrayItemText(MapWindow.Decide(Word, null)));
        Assert.Equal("This is…", MapWindow.TrayItemText(MapWindow.Decide(Word, new TrackerRead<WindowLookup>(CoverageFetch.Unavailable))));
        Assert.Null(MapWindow.TrayItemText(MapWindow.Decide(Word, new TrackerRead<WindowLookup>(CoverageFetch.NotSupported))));
        Assert.Equal("This is… (Microsoft Word)", MapWindow.TrayItemText(MapWindow.Decide(Word, Answer())));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, MapWindowResult.Mapped)]
    [InlineData(HttpStatusCode.Conflict, MapWindowResult.AlreadyMapped)]
    [InlineData(HttpStatusCode.NotFound, MapWindowResult.ActivityGone)]
    [InlineData(HttpStatusCode.BadRequest, MapWindowResult.Refused)]
    [InlineData(HttpStatusCode.ServiceUnavailable, MapWindowResult.Failed)]
    [InlineData(HttpStatusCode.Forbidden, MapWindowResult.Failed)]
    public void EachAnswer_MeansOneThing(HttpStatusCode status, MapWindowResult expected) =>
        Assert.Equal(expected, MapWindow.Classify(status));

    // ── The picker's list ────────────────────────────────────────────────────

    private static readonly List<TrackerActivity> Activities =
        [new(1, "Email"), new(2, "Meetings"), new(3, "Thesis"), new(4, "Úlohy do školy")];

    [Fact]
    public void TheSuggested_ComeFirst_OnceEach_ThenTheRestByName()
    {
        var suggested = MapWindow.Suggested([3], ["activity:2", "label:Work · Writing", "unmapped", "activity:3"], [99, 1]);

        Assert.Equal([3L, 2L, 1L, 4L], MapWindow.Ordered(Activities, suggested).Select(a => a.Id));
    }

    [Theory]
    [InlineData("the", new long[] { 3 })]
    [InlineData("ULOHY skol", new long[] { 4 })]
    [InlineData("  ", new long[] { 1, 2, 3, 4 })]
    [InlineData("nothing", new long[0])]
    public void TheSearch_IgnoresCaseAndAccents_AndMatchesEveryWord(string query, long[] expected) =>
        Assert.Equal(expected, MapWindow.Filter(Activities, query).Select(a => a.Id));

    // ── The two calls ────────────────────────────────────────────────────────

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"map-window-{Guid.NewGuid():N}");
    private readonly FakeServer _server = new();

    private ApiClient Api() =>
        new(new AppConfig { FilePath = Path.Combine(_dir, "config.json"), ApiBaseUrl = "https://server.test", RefreshToken = "refresh" }, _server);

    [Fact]
    public async Task TheLookup_SendsTheWindowInTheBody_AndReadsTheAnswer()
    {
        using var api = Api();
        _server.WindowAnswer = """{ "target": null, "mappedTo": null, "isBrowser": true, "siteName": "Gmail" }""";

        var read = await api.LookUpWindowAsync(Gmail, TestContext.Current.CancellationToken);

        Assert.Equal(CoverageFetch.Fetched, read.Status);
        Assert.Equal("Gmail", read.Value!.SiteName);
        var (path, body) = Assert.Single(_server.Calls, c => c.Path == "/api/tracker/desktop/window");
        Assert.Equal("""{"processName":"chrome","productName":"Google Chrome","windowTitle":"Inbox - you@example.com - Gmail"}""", body);
        Assert.Equal("/api/tracker/desktop/window", path);
    }

    [Fact]
    public async Task AServerWithoutTheLookup_IsNotSupported()
    {
        using var api = Api();
        _server.WindowStatus = HttpStatusCode.NotFound;

        Assert.Equal(CoverageFetch.NotSupported, (await api.LookUpWindowAsync(Word, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task TheRule_IsPostedToTheRules_AndItsAnswerRead()
    {
        using var api = Api();

        var (result, mapped) = await api.MapWindowAsync(new MapWindowRequest("chrome", "Gmail", MapWindow.Contains, 21), TestContext.Current.CancellationToken);

        Assert.Equal(MapWindowResult.Mapped, result);
        Assert.Equal((5L, "Meetings"), (mapped!.RuleId, mapped.MappedTo));
        var (_, body) = Assert.Single(_server.Calls, c => c.Path == "/api/tracker/desktop/rules");
        Assert.Equal("""{"processName":"chrome","windowTitle":"Gmail","titleMatch":"Contains","activityId":21}""", body);
    }

    [Fact]
    public async Task ARefusedRule_SaysWhy_AndReadsNothing()
    {
        using var api = Api();
        _server.RulesStatus = HttpStatusCode.Conflict;

        var (result, mapped) = await api.MapWindowAsync(new MapWindowRequest("slack", null, null, 21), TestContext.Current.CancellationToken);

        Assert.Equal(MapWindowResult.AlreadyMapped, result);
        Assert.Null(mapped);
    }

    // ── The before-upload filter's rules ─────────────────────────────────────

    [Fact]
    public void MarkStale_MakesTheRulesDue_AndKeepsThemKnown()
    {
        var rules = new TrackerRules();
        var now = DateTime.UtcNow;
        rules.MarkStale(); // nothing known yet: stays unknown, the pass still waits for a first download
        Assert.False(rules.IsKnown);

        rules.Replace([], "\"etag\"", now);
        Assert.False(rules.IsDue(now, TimeSpan.FromMinutes(5)));

        rules.MarkStale();
        Assert.True(rules.IsKnown);
        Assert.True(rules.IsDue(now, TimeSpan.FromMinutes(5)));
        Assert.Equal("\"etag\"", rules.ETag);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public List<(string Path, string Body)> Calls { get; } = [];
        public string WindowAnswer { get; set; } = """{ "target": null, "mappedTo": null, "isBrowser": false, "siteName": null }""";
        public HttpStatusCode WindowStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode RulesStatus { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add((path, body));

            return path switch
            {
                "/api/auth/tracker/refresh" => Json("""{ "accessToken": "access", "refreshToken": "refresh-2" }"""),
                "/api/tracker/desktop/window" => Json(WindowAnswer, WindowStatus),
                "/api/tracker/desktop/rules" => Json("""{ "ruleId": 5, "mappedTo": "Meetings" }""", RulesStatus),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
