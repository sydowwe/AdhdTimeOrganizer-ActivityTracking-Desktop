using Serilog;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Services;

/// <param name="Pending">Thoughts and stop notes on disk still to deliver.</param>
/// <param name="Refused">Thoughts and stop notes the server refused; kept on disk, never sent again.</param>
/// <param name="Held">
/// Why the thoughts wait longer than a pass, if they do: <see cref="CaptureSendResult.NotSupported"/> or
/// <see cref="CaptureSendResult.NoPriority"/>. A stop note's hold is not said: the tray's capture item speaks for thoughts.
/// </param>
public sealed record CaptureStatus(int Pending, int Refused, CaptureSendResult? Held);

/// <summary>
/// The send loop's capture tick: delivers parked thoughts and stop notes oldest first — a thought through
/// <c>POST /api/tracker/capture</c>, a stop note through <c>POST /api/tracker/stop-note</c> — and stops at the first that has
/// to wait — offline, a server error, signed out — since the rest would wait the same way. Counts and ids in the log, never the
/// text.
/// </summary>
/// <remarks>
/// A server from before a route (404) and an account with no task priority (409) are true of every item of that kind, not of
/// one, so that kind is left for <see cref="CaptureQueue.HoldFor"/> rather than asked every ten seconds — and only that kind:
/// a server that has the capture route but not yet the stop note's still takes thoughts (prompt 27). A new item
/// (<see cref="Wake"/>) asks at once anyway: the user may have just deployed the server or added a priority.
/// </remarks>
public sealed class CaptureDelivery(CaptureQueue queue, Func<CaptureItem, CancellationToken, Task<CaptureSendResult>> send)
{
    private const int PerPass = 20;

    private readonly ILogger _log = Log.ForContext<CaptureDelivery>();

    // Written on the send loop; Wake comes from the UI thread and the status read from the tray's timer.
    private readonly Lock _gate = new();
    private readonly Dictionary<CaptureKind, (DateTime UntilUtc, CaptureSendResult Reason)> _holds = new();

    /// <summary>Something was just parked: the next pass sends, held or not.</summary>
    public void Wake()
    {
        lock (_gate) _holds.Clear();
    }

    public CaptureStatus Status()
    {
        var summary = queue.Summary();
        lock (_gate)
            return new CaptureStatus(summary.Pending, summary.Refused,
                summary.Pending > 0 && _holds.TryGetValue(CaptureKind.Thought, out var hold) ? hold.Reason : null);
    }

    public async Task TickAsync(DateTime nowUtc, CancellationToken ct)
    {
        HashSet<CaptureKind> held;
        lock (_gate)
        {
            foreach (var kind in _holds.Where(h => nowUtc >= h.Value.UntilUtc).Select(h => h.Key).ToList())
                _holds.Remove(kind);
            held = [.. _holds.Keys];
        }

        if (held.Count == Enum.GetValues<CaptureKind>().Length) return;

        var pending = queue.Pending(PerPass);
        if (pending.Count == 0)
        {
            lock (_gate) _holds.Clear();
            return;
        }

        foreach (var item in pending)
        {
            if (held.Contains(item.Kind)) continue;

            var result = await send(item, ct);
            switch (result)
            {
                case CaptureSendResult.Delivered:
                    queue.Remove(item);
                    _log.Information("{Kind} {CaptureId} delivered", item.Kind, item.Id);
                    continue;

                case CaptureSendResult.Refused:
                    queue.MarkRefused(item);
                    _log.Warning("{Kind} {CaptureId} refused by the server — kept on disk, not sent again", item.Kind, item.Id);
                    continue;

                case CaptureSendResult.NotSupported:
                case CaptureSendResult.NoPriority:
                    lock (_gate) _holds[item.Kind] = (nowUtc + CaptureQueue.HoldFor, result);
                    held.Add(item.Kind);
                    _log.Information("{Kind} items held for {Minutes} min: {Reason}", item.Kind, CaptureQueue.HoldFor.TotalMinutes, result);
                    continue;

                default:
                    return;
            }
        }
    }
}
