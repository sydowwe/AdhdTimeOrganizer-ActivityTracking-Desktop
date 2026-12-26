using System.Text.Json;
using System.Text.Json.Nodes;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Models;
using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The tracker half of the wire contract: <c>DesktopTrackerWire.samples.json</c> is what the server's heartbeat and
/// <c>coverage</c> send — the server's tests check that against its DTOs and live endpoints — and here the same
/// file goes through this repo's models (<c>Models/ServerResolution.cs</c>).
/// </summary>
/// <remarks>
/// A model that disagrees fails silently: a renamed field reads as null, so the tray shows no "now" and the drift
/// nudge never comes, while every window is still sent. The file is the server's
/// (<c>AdhdTimeOrganizer.Tracking/application/dto/response/desktop/</c>); change it there and copy it here.
/// </remarks>
public class WireSampleTests
{
    private const string SamplesFileName = "DesktopTrackerWire.samples.json";

    private static readonly Lazy<JsonNode> Samples = new(() => JsonNode.Parse(File.ReadAllText(SamplesPath()))!);

    [Fact]
    public void TheHeartbeatSample_ReadsThroughTheTrackerModels()
    {
        var response = ApiClient.ReadHeartbeatResponse(Samples.Value["heartbeat"]!.ToJsonString());

        Assert.NotNull(response);
        Assert.Equal(4, response.ProcessedCount);
        Assert.Equal(
            new (string?, long?, string?, int, bool?)[]
            {
                ("Activity", 12, "Thesis", 25, true),
                ("RoleOrCategory", null, "Leisure · Video", 15, false),
                (null, null, null, 12, null),
                ("Ignored", null, null, 8, null)
            },
            response.Resolution.Select(r => (r.Target, r.ActivityId, r.Name, r.ActiveSeconds, r.OnPlan)));
        // The time chime follows it: misread, every distraction reads as "no" and nothing is chimed unless ticked by hand.
        Assert.Equal(new[] { false, true, false, false }, response.Resolution.Select(r => r.IsDistraction));

        var block = Assert.Single(response.Planned);
        Assert.Equal((7L, 12L, "Thesis"), (block.PlannerTaskId, block.ActivityId, block.ActivityName));
        Assert.Equal(new DateTime(2026, 10, 18, 9, 0, 0, DateTimeKind.Utc), block.StartsAtUtc);
        Assert.Equal(new DateTime(2026, 10, 18, 9, 30, 0, DateTimeKind.Utc), block.EndsAtUtc);
        Assert.Equal(DateTimeKind.Utc, block.EndsAtUtc.Kind);
        Assert.True(block.InProgress);
        Assert.Equal((false, true, false), (block.IsOptional, block.IsCritical, block.IsFixed));
        // Prompt 27: where the user stopped last time — misread, the ramp and the tray never say it.
        Assert.Equal("section 3.2", block.LastStopNote);

        // And it means what the server meant: 25 s on plan against 15 s off, the unmapped 12 s left out.
        var verdict = MinuteVerdict.From(block.StartsAtUtc, response);
        Assert.True(verdict.OnPlan);
        Assert.Equal("Leisure · Video", verdict.OffPlanName);

        // The start ramp's half: the next block today, and a timer known not to run — not null, which is an older server.
        var next = response.Next;
        Assert.NotNull(next);
        Assert.Equal((8L, 15L, "Email", false), (next.PlannerTaskId, next.ActivityId, next.ActivityName, next.InProgress));
        Assert.Equal(new DateTime(2026, 10, 18, 9, 30, 0, DateTimeKind.Utc), next.StartsAtUtc);
        // Misread, the ramp asks to start the dentist's.
        Assert.Equal((true, false, true), (next.IsOptional, next.IsCritical, next.IsFixed));
        Assert.Null(next.LastStopNote);
        Assert.False(response.TimerRunning);
    }

    /// <summary>A server from before the start ramp sends neither: no next block, and a timer it can't speak for.</summary>
    [Fact]
    public void AHeartbeatFromBeforeTheStartRamp_ReadsAsNoNext_AndTimerUnknown()
    {
        var response = ApiClient.ReadHeartbeatResponse("""{"processedCount":1,"resolution":[],"planned":[]}""");

        Assert.NotNull(response);
        Assert.Null(response.Next);
        Assert.Null(response.TimerRunning);
    }

    [Fact]
    public void TheCoverageSample_ReadsThroughTheTrackerModels()
    {
        var coverage = Samples.Value["coverage"]!.Deserialize<TrackerCoverage>();

        Assert.NotNull(coverage);
        Assert.Equal((7, 43200, 16200), (coverage.Days, coverage.TrackedSeconds, coverage.MappedSeconds));
        Assert.Equal(new[] { ("slack", "Slack", 9000), ("chrome", "Google Chrome", 5400) },
            coverage.Uncovered.Select(a => (a.ProcessName, a.ProductName, a.ActiveSeconds)));
    }

    [Fact]
    public void TheUnmappedSample_ReadsThroughTheTrackerModels()
    {
        var unmapped = Samples.Value["unmapped"]!.Deserialize<UnmappedToday>();

        Assert.NotNull(unmapped);
        Assert.Equal(("2026-10-19", 21600L, 7800L), (unmapped.Date, unmapped.TrackedSeconds, unmapped.UnmappedSeconds));
        Assert.Equal(new[] { ("discord", "Discord", 3000L, false), ("chrome", "Google Chrome", 1800L, true) },
            unmapped.Apps.Select(a => (a.ProcessName, a.ProductName, a.ActiveSeconds, a.IsBrowser)));
    }

    /// <summary>A moment read as <see cref="DateTime.MinValue"/> would put the evening in the year 1: an invite at every start.</summary>
    [Fact]
    public void TheEveningMomentSample_ReadsThroughTheTrackerModels()
    {
        var moment = Samples.Value["eveningMoment"]!.Deserialize<EveningMoment>();

        Assert.NotNull(moment);
        Assert.True(moment.Enabled);
        Assert.Equal(new DateTime(2026, 10, 19, 20, 30, 0, DateTimeKind.Utc), moment.MomentUtc);
        Assert.Equal(DateTimeKind.Utc, moment.MomentUtc.Kind);
        Assert.Equal(new DateOnly(2026, 10, 19), moment.Date);
        Assert.Equal(new DateTime(2026, 10, 18, 20, 30, 0, DateTimeKind.Utc), moment.PreviousMomentUtc);
        Assert.Equal(new DateOnly(2026, 10, 18), moment.PreviousDate);
    }

    /// <summary>
    /// Quick capture (prompt 08), the one thing the tracker writes besides minutes, so the other way round: what it sends must
    /// be exactly the sample, which the server checks binds. A renamed <c>text</c> is a 400 the queue keeps for good.
    /// </summary>
    [Fact]
    public void TheCaptureRequest_IsWrittenAsTheSample()
    {
        var written = JsonSerializer.SerializeToNode(new CaptureRequest("Email the landlord"));

        Assert.True(JsonNode.DeepEquals(Samples.Value["captureRequest"], written), written?.ToJsonString());
    }

    /// <summary>
    /// "Where I stopped" (prompt 27), written exactly as the sample, which the server checks binds: a renamed
    /// <c>plannerTaskId</c> binds as 0 and is a 400 the queue keeps for good.
    /// </summary>
    [Fact]
    public void TheStopNoteRequest_IsWrittenAsTheSample()
    {
        var written = JsonSerializer.SerializeToNode(new StopNoteRequest(7, "section 3.2"));

        Assert.True(JsonNode.DeepEquals(Samples.Value["stopNoteRequest"], written), written?.ToJsonString());
    }

    /// <summary>
    /// The gone block's 404 (prompt 27), read as the server sends it: misread, a deleted block's note would be waited out as an old
    /// server's forever instead of set aside.
    /// </summary>
    [Fact]
    public void TheStopNoteRefusal_ReadsAsAGoneBlock()
    {
        var problem = Samples.Value["stopNoteRefused"]!.Deserialize<StopNoteProblem>();

        Assert.Equal(CaptureSendResult.Refused, StopNote.Classify(System.Net.HttpStatusCode.NotFound, problem!.Reason));
    }

    /// <summary>
    /// The break report (prompt 10), written exactly as the sample, which the server checks binds: a renamed field is a 400 the
    /// reporter drops, and the phone never hears of the break. Instants go out in UTC with their <c>Z</c>.
    /// </summary>
    [Fact]
    public void TheBreakRequest_IsWrittenAsTheSample()
    {
        var start = new DateTime(2026, 10, 18, 10, 4, 30, DateTimeKind.Utc);
        var written = JsonSerializer.SerializeToNode(BreakRequest.From(new BreakReport(start, start.AddMinutes(10), null)));

        Assert.True(JsonNode.DeepEquals(Samples.Value["breakRequest"], written), written?.ToJsonString());
    }

    /// <summary>
    /// The away answer (prompt 23), written exactly as the sample, which the server checks binds: a renamed <c>activityId</c> is
    /// a 400 the reporter drops, and the answer is lost without a word.
    /// </summary>
    [Fact]
    public void TheAwayRequest_IsWrittenAsTheSample()
    {
        var from = new DateTime(2026, 10, 18, 11, 2, 10, DateTimeKind.Utc);
        var written = JsonSerializer.SerializeToNode(AwayRequest.Of(new AwayAnswered(from, new DateTime(2026, 10, 18, 11, 49, 40), 21)));

        Assert.True(JsonNode.DeepEquals(Samples.Value["awayRequest"], written), written?.ToJsonString());
    }

    /// <summary>
    /// One heartbeat entry, written exactly as the sample (server prompt 13 added the sample, for <c>backgroundSoundSeconds</c>),
    /// with the options <c>JsonContent.Create</c> sends it under. The server checks every field binds: a renamed one reads as
    /// null there, and a "count while playing sound" rule then credits nothing, with every minute still a 200.
    /// </summary>
    [Fact]
    public void TheHeartbeatEntry_IsWrittenAsTheSample()
    {
        var entry = new ActivityEntry
        {
            ProcessName = "spotify.exe",
            WindowTitle = "Lecture 4",
            ExecutablePath = @"C:\Program Files\Spotify\Spotify.exe",
            ProductName = "Spotify",
            ActiveSeconds = 10,
            BackgroundSeconds = 45,
            BackgroundSoundSeconds = 30,
            ActiveMonitor = 1,
            IsPlayingSound = true,
            IsFullscreen = false,
            SwitchCount = 2,
            IsInCall = false
        };

        var written = JsonSerializer.SerializeToNode(entry, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.True(JsonNode.DeepEquals(Samples.Value["heartbeatEntry"], written), written?.ToJsonString());
    }

    [Fact]
    public void TheActivitiesAndAwaySamples_ReadThroughTheTrackerModels()
    {
        var activities = Samples.Value["activities"]!.Deserialize<TrackerActivities>();
        var recorded = Samples.Value["awayRecorded"]!.Deserialize<AwayRecorded>();

        Assert.Equal([new TrackerActivity(21, "Meetings"), new TrackerActivity(22, "Rest")], activities!.Activities);
        Assert.Equal(2850, recorded!.RecordedSeconds);

        var known = Samples.Value["awayKnown"]!.Deserialize<AwayKnown>();
        Assert.Equal((600, 1260), (known!.RecordedSeconds, known.PhoneSeconds));
        Assert.Equal([new AwayPhoneApp("YouTube", 900), new AwayPhoneApp("Instagram", 300)], known.PhoneApps);
    }

    /// <summary>
    /// "This is…" (prompt 29): both requests written exactly as the samples, which the server checks bind — a renamed
    /// <c>titleMatch</c> is a 400 for every page rule, a renamed <c>windowTitle</c> in the lookup reads every page as untitled.
    /// </summary>
    [Fact]
    public void TheWindowRequests_AreWrittenAsTheSamples()
    {
        var lookup = JsonSerializer.SerializeToNode(new WindowLookupRequest("chrome", "Google Chrome", "Inbox - Gmail"));
        var map = JsonSerializer.SerializeToNode(new MapWindowRequest("chrome", "Gmail", MapWindow.Contains, 21));

        Assert.True(JsonNode.DeepEquals(Samples.Value["windowRequest"], lookup), lookup?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(Samples.Value["mapWindowRequest"], map), map?.ToJsonString());
    }

    [Fact]
    public void TheWindowSamples_ReadThroughTheTrackerModels()
    {
        var window = Samples.Value["window"]!.Deserialize<WindowLookup>();
        var mapped = Samples.Value["windowMapped"]!.Deserialize<WindowMapped>();

        Assert.Equal(new WindowLookup { Target = null, MappedTo = null, IsBrowser = true, SiteName = "Gmail" }, window);
        Assert.Equal((5L, "Meetings"), (mapped!.RuleId, mapped.MappedTo));
    }

    [Fact]
    public void TheCapturedSample_ReadsThroughTheTrackerModels()
    {
        var captured = Samples.Value["captured"]!.Deserialize<CaptureResponse>();

        Assert.Equal(("added", 41L, 3L), (captured!.Outcome, captured.TodoListItemId, captured.TodoListId));
    }

    /// <summary>A field the server sends and the tracker's model has no member for is a field the tracker can never read.</summary>
    [Theory]
    [InlineData("heartbeat", typeof(HeartbeatResponse))]
    [InlineData("coverage", typeof(TrackerCoverage))]
    [InlineData("unmapped", typeof(UnmappedToday))]
    [InlineData("eveningMoment", typeof(EveningMoment))]
    [InlineData("captured", typeof(CaptureResponse))]
    [InlineData("activities", typeof(TrackerActivities))]
    [InlineData("awayRecorded", typeof(AwayRecorded))]
    [InlineData("awayKnown", typeof(AwayKnown))]
    [InlineData("stopNoteRefused", typeof(StopNoteProblem))]
    [InlineData("window", typeof(WindowLookup))]
    [InlineData("windowMapped", typeof(WindowMapped))]
    public void TheTrackerModels_HaveEveryFieldTheServerSends(string sample, Type model)
    {
        var node = Samples.Value[sample]!;
        var read = JsonSerializer.SerializeToNode(node.Deserialize(model), model)!;

        Assert.Equal(FieldsOf(node).Order(), FieldsOf(read).Order());
    }

    /// <summary>
    /// The server's copy must be this file. Skipped where the server repo is not checked out next to this one. Line
    /// endings are normalized because git may check either copy out with CRLF.
    /// </summary>
    [Fact]
    public void ServerCopy_IsIdenticalToThisOne()
    {
        var serverRepo = Path.GetFullPath(Path.Combine(RepositoryRoot(), "..", "AdhdTimeOrganizer"));
        if (!Directory.Exists(serverRepo))
            Assert.Skip($"The server repo is not checked out at {serverRepo}.");

        var serverCopy = Path.Combine(serverRepo, "AdhdTimeOrganizer.Tracking", "application", "dto", "response", "desktop", SamplesFileName);

        Assert.True(File.Exists(serverCopy), $"the server's tests check the same samples at {serverCopy}");
        Assert.True(Normalize(File.ReadAllText(serverCopy)) == Normalize(File.ReadAllText(SamplesPath())),
            $"copy {serverCopy} over {SamplesPath()} and update Models/ServerResolution.cs for whatever changed");
    }

    /// <summary>Every field path in a document, arrays collapsed: <c>resolution[].onPlan</c>.</summary>
    private static HashSet<string> FieldsOf(JsonNode node, string path = "")
    {
        var fields = new HashSet<string>();
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj)
                {
                    var child = path.Length == 0 ? name : $"{path}.{name}";
                    fields.Add(child);
                    if (value is not null) fields.UnionWith(FieldsOf(value, child));
                }
                break;
            case JsonArray array:
                foreach (var item in array.OfType<JsonNode>())
                    fields.UnionWith(FieldsOf(item, path + "[]"));
                break;
        }
        return fields;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string SamplesPath() =>
        Path.Combine(RepositoryRoot(), "AdhdTimeOrganizer.ActivityTracking.Desktop.Tests", SamplesFileName);

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AdhdTimeOrganizer.ActivityTracking.Desktop.sln")))
            directory = directory.Parent;

        Assert.True(directory is not null, $"the samples are read from the source tree, above {AppContext.BaseDirectory}");
        return directory!.FullName;
    }
}
