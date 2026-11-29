using System.Text.Json.Serialization;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Models;

/// <summary>
/// <c>POST /api/tracker/capture</c>: one thought for the user's capture list. The route is shared with the phone, whose share
/// sheet also sends a <c>url</c>; the desktop never has one, so the field is not here. User-authored: never log it.
/// </summary>
public sealed record CaptureRequest([property: JsonPropertyName("text")] string Text);

/// <summary>
/// <c>POST /api/tracker/stop-note</c> (prompt 27): "where I stopped" on the block it was written for, shared with the phone.
/// User-authored: never log <see cref="Text"/>.
/// </summary>
public sealed record StopNoteRequest(
    [property: JsonPropertyName("plannerTaskId")] long PlannerTaskId,
    [property: JsonPropertyName("text")] string Text);

/// <summary>
/// The body of the stop note's 404 when the block is gone (<c>noBlock</c>). A 404 without it is a server from before the route.
/// </summary>
public sealed record StopNoteProblem
{
    public const string NoBlock = "noBlock";

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }
}

/// <summary>What the server did with a capture. Every outcome (<c>added</c>, <c>alreadyOpen</c>, <c>reopened</c>) means it is on the list.</summary>
public sealed record CaptureResponse
{
    [JsonPropertyName("outcome")]
    public string? Outcome { get; init; }

    [JsonPropertyName("todoListItemId")]
    public long TodoListItemId { get; init; }

    [JsonPropertyName("todoListId")]
    public long TodoListId { get; init; }
}
