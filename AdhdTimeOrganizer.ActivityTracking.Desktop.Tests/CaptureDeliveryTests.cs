using AdhdTimeOrganizer.ActivityTracking.Desktop.Services;
using Xunit;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Tests;

/// <summary>
/// The send loop's capture tick, against a scripted send: what each answer does to the files, and when the queue waits.
/// The wire itself — route, body, a real token — is <see cref="SendLoopTests"/>'s.
/// </summary>
public sealed class CaptureDeliveryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 8, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "capture-delivery-" + Guid.NewGuid().ToString("N"));
    private readonly CaptureQueue _queue;
    private readonly List<string> _sent = [];
    private readonly Queue<CaptureSendResult> _answers = new();

    public CaptureDeliveryTests() => _queue = new CaptureQueue(_directory);

    [Fact]
    public async Task Delivered_Thoughts_LeaveTheQueue_OldestFirst()
    {
        Park("Email the landlord", "Buy stamps");
        var delivery = Delivery(CaptureSendResult.Delivered, CaptureSendResult.Delivered);

        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal(["Email the landlord", "Buy stamps"], _sent);
        Assert.Equal(new CaptureStatus(0, 0, null), delivery.Status());
    }

    /// <summary>Offline or signed out is true of the next one too: the pass stops, and nothing leaves the disk.</summary>
    [Theory]
    [InlineData(CaptureSendResult.Later)]
    [InlineData(CaptureSendResult.SignedOut)]
    public async Task AThoughtThatMustWait_StopsThePass_AndStays(CaptureSendResult answer)
    {
        Park("Email the landlord", "Buy stamps");
        var delivery = Delivery(answer);

        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal(["Email the landlord"], _sent);
        Assert.Equal(new CaptureStatus(2, 0, null), delivery.Status());
    }

    [Fact]
    public async Task ARefusedThought_IsSetAside_AndTheNextOneStillGoes()
    {
        Park("Email the landlord", "Buy stamps");
        var delivery = Delivery(CaptureSendResult.Refused, CaptureSendResult.Delivered);

        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal(["Email the landlord", "Buy stamps"], _sent);
        Assert.Equal(new CaptureStatus(0, 1, null), delivery.Status());
    }

    /// <summary>
    /// An old server (404) or an account with no task priority (409) is true of every thought: the queue waits
    /// <see cref="CaptureQueue.HoldFor"/> instead of asking every ten seconds, says why, and a new capture asks at once.
    /// </summary>
    [Theory]
    [InlineData(CaptureSendResult.NotSupported)]
    [InlineData(CaptureSendResult.NoPriority)]
    public async Task AServerThatCantTakeThem_HoldsTheQueue_UntilANewCaptureOrTheHoldIsOver(CaptureSendResult answer)
    {
        Park("Email the landlord");
        var delivery = Delivery(answer, CaptureSendResult.Delivered);

        await delivery.TickAsync(Now, CancellationToken.None);
        await delivery.TickAsync(Now.AddMinutes(10), CancellationToken.None);

        Assert.Single(_sent);
        Assert.Equal(new CaptureStatus(1, 0, answer), delivery.Status());

        await delivery.TickAsync(Now + CaptureQueue.HoldFor, CancellationToken.None);

        Assert.Equal(2, _sent.Count);
        Assert.Equal(new CaptureStatus(0, 0, null), delivery.Status());
    }

    [Fact]
    public async Task ANewCapture_EndsTheHold()
    {
        Park("Email the landlord");
        var delivery = Delivery(CaptureSendResult.NotSupported, CaptureSendResult.Delivered, CaptureSendResult.Delivered);
        await delivery.TickAsync(Now, CancellationToken.None);

        Park("Buy stamps");
        delivery.Wake();
        await delivery.TickAsync(Now.AddMinutes(1), CancellationToken.None);

        Assert.Equal(["Email the landlord", "Email the landlord", "Buy stamps"], _sent);
        Assert.Equal(new CaptureStatus(0, 0, null), delivery.Status());
    }

    // ---- stop notes (prompt 27) -------------------------------------------------------------------------------

    /// <summary>A stop note rides the same queue, in order, and reaches the send as its own kind with its block.</summary>
    [Fact]
    public async Task AStopNote_IsDeliveredInOrder_AsItsOwnKind_WithItsBlock()
    {
        Park("Email the landlord");
        ParkStopNote(7, "section 3.2");
        var delivery = Delivery(CaptureSendResult.Delivered, CaptureSendResult.Delivered);

        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal(["Email the landlord", "section 3.2"], _sent);
        Assert.Equal([(CaptureKind.Thought, null), (CaptureKind.StopNote, 7L)], _sentKinds);
        Assert.Equal(new CaptureStatus(0, 0, null), delivery.Status());
    }

    /// <summary>A failed send waits like a capture's: the note stays on disk and the pass stops.</summary>
    [Fact]
    public async Task AStopNoteThatMustWait_Stays()
    {
        ParkStopNote(7, "section 3.2");
        var delivery = Delivery(CaptureSendResult.Later);

        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal(new CaptureStatus(1, 0, null), delivery.Status());
        var item = Assert.Single(_queue.Pending(10));
        Assert.Equal((CaptureKind.StopNote, (long?)7, "section 3.2"), (item.Kind, item.PlannerTaskId, item.Text));
    }

    /// <summary>
    /// A server with the capture route but not yet the stop note's (a bare 404): only stop notes wait the hold, and the thought
    /// behind the note still goes. The tray's capture item doesn't say "can't take them": its thoughts can be taken.
    /// </summary>
    [Fact]
    public async Task AServerWithoutTheStopNoteRoute_HoldsOnlyStopNotes()
    {
        ParkStopNote(7, "section 3.2");
        Park("Email the landlord");
        var delivery = Delivery(CaptureSendResult.NotSupported, CaptureSendResult.Delivered);

        await delivery.TickAsync(Now, CancellationToken.None);
        await delivery.TickAsync(Now.AddMinutes(10), CancellationToken.None);

        Assert.Equal(["section 3.2", "Email the landlord"], _sent);
        Assert.Equal(new CaptureStatus(1, 0, null), delivery.Status());
    }

    /// <summary>A block deleted while the note waited (404 <c>noBlock</c>, read as refused): kept on disk, never sent again.</summary>
    [Fact]
    public async Task AStopNoteForAGoneBlock_IsKeptAsRefused_NeverSentAgain()
    {
        ParkStopNote(7, "section 3.2");
        var delivery = Delivery(CaptureSendResult.Refused);

        await delivery.TickAsync(Now, CancellationToken.None);
        await delivery.TickAsync(Now.AddMinutes(1), CancellationToken.None);

        Assert.Single(_sent);
        Assert.Equal(new CaptureStatus(0, 1, null), delivery.Status());
        Assert.Single(Directory.GetFiles(_directory, "*.json"));
    }

    /// <summary>A restart: a new queue over the same folder reads the note back as a stop note for its block.</summary>
    [Fact]
    public async Task AQueuedStopNote_OutlivesARestart()
    {
        ParkStopNote(7, "section 3.2");

        var afterRestart = new CaptureQueue(_directory);
        var delivery = new CaptureDelivery(afterRestart, (item, _) =>
        {
            _sentKinds.Add((item.Kind, item.PlannerTaskId));
            return Task.FromResult(CaptureSendResult.Delivered);
        });
        await delivery.TickAsync(Now, CancellationToken.None);

        Assert.Equal([(CaptureKind.StopNote, 7L)], _sentKinds);
        Assert.Equal(new CaptureSummary(0, 0), afterRestart.Summary());
    }

    /// <summary>A second apart, across calls too: the queue's order is the order they were parked in.</summary>
    private void Park(params string[] texts)
    {
        foreach (var text in texts)
        {
            _parkedAt = _parkedAt.AddSeconds(1);
            _queue.Add(text, _parkedAt);
        }
    }

    private void ParkStopNote(long plannerTaskId, string text)
    {
        _parkedAt = _parkedAt.AddSeconds(1);
        Assert.NotNull(_queue.AddStopNote(plannerTaskId, text, _parkedAt));
    }

    private DateTime _parkedAt = Now.AddMinutes(-5);

    private readonly List<(CaptureKind, long?)> _sentKinds = [];

    private CaptureDelivery Delivery(params CaptureSendResult[] answers)
    {
        foreach (var answer in answers) _answers.Enqueue(answer);
        return new CaptureDelivery(_queue, (item, _) =>
        {
            _sent.Add(item.Text);
            _sentKinds.Add((item.Kind, item.PlannerTaskId));
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : CaptureSendResult.Later);
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
