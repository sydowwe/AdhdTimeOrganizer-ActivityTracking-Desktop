namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>
/// The tracker's one display name (prompt 22.5, review L17; decided 2026-11-24). <see cref="Full"/> wherever Windows lists
/// apps side by side — Task Manager and Startup apps (the exe's <c>AssemblyTitle</c> / <c>Product</c> in the csproj), the
/// notification settings and Action Center (the toast registration), the installer (<c>--packTitle</c> in
/// <c>scripts/release.ps1</c>) — so it can't be taken for the separate desktop app. <see cref="Short"/> where the context
/// already says which app it is: the tray, window titles, toast and balloon titles.
/// </summary>
/// <remarks>
/// Only names shown to people. The exe, the assembly, the package id, the <c>Run</c> entry, the mutex and the data folders
/// keep theirs — CLAUDE.md, "Releasing", says what breaks.
/// </remarks>
internal static class AppName
{
    public const string Full = "AdhdTimeOrganizer Activity Tracker";
    public const string Short = "Activity Tracker";
}
