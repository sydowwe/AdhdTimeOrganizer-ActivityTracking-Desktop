using System.Text.Json.Serialization;

namespace AdhdTimeOrganizer.ActivityTracking.Desktop.Models;

/// <summary>
/// "What is the window in front?" (<c>POST /api/tracker/desktop/window</c>, servers from 2026-12-01, prompt 29): the window as it
/// would be uploaded — process, product and the normalized title after the local privacy rules. Pinned as <c>windowRequest</c> in
/// <c>DesktopTrackerWire.samples.json</c>. A body, not a query string, so the title never lands in an access log.
/// </summary>
public sealed record WindowLookupRequest(
    [property: JsonPropertyName("processName")] string ProcessName,
    [property: JsonPropertyName("productName")] string ProductName,
    [property: JsonPropertyName("windowTitle")] string WindowTitle);

/// <summary>
/// What the server's matcher resolves the window to, and what "This is…" may offer for it. Pinned as <c>window</c>.
/// </summary>
public sealed record WindowLookup
{
    /// <summary>
    /// <c>Activity</c>, <c>RoleOrCategory</c>, <c>Ignored</c>, or null when no rule matches. A string, like the heartbeat's
    /// <c>target</c>, so a target a later server adds can't fail the parse.
    /// </summary>
    [JsonPropertyName("target")]
    public string? Target { get; init; }

    /// <summary>The activity's name, or "role · category". User-authored: shown, never logged.</summary>
    [JsonPropertyName("mappedTo")]
    public string? MappedTo { get; init; }

    /// <summary>A browser: mapped page by page, never by its process.</summary>
    [JsonPropertyName("isBrowser")]
    public bool IsBrowser { get; init; }

    /// <summary>For a browser, the title's last segment ("Gmail"); null when there is none. User-authored.</summary>
    [JsonPropertyName("siteName")]
    public string? SiteName { get; init; }
}

/// <summary>
/// "This is… Thesis" (<c>POST /api/tracker/desktop/rules</c>): an app by its process (<see cref="WindowTitle"/> null), or a
/// browser page by its title, <c>Contains</c> (the site) or <c>Exact</c> (this page). Pinned as <c>mapWindowRequest</c>.
/// </summary>
public sealed record MapWindowRequest(
    [property: JsonPropertyName("processName")] string ProcessName,
    [property: JsonPropertyName("windowTitle")] string? WindowTitle,
    [property: JsonPropertyName("titleMatch")] string? TitleMatch,
    [property: JsonPropertyName("activityId")] long ActivityId);

/// <summary>The rule the server wrote (pinned as <c>windowMapped</c>).</summary>
public sealed record WindowMapped
{
    [JsonPropertyName("ruleId")]
    public long RuleId { get; init; }

    /// <summary>The activity's name. User-authored: shown, never logged.</summary>
    [JsonPropertyName("mappedTo")]
    public string MappedTo { get; init; } = "";
}
