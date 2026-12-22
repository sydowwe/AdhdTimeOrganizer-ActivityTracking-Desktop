# Layout: the full file map

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Layout

| Path | What lives there |
|---|---|
| `Program.cs` | Velopack's hooks (first line — see "Releasing"), logging (Serilog → `%LOCALAPPDATA%\AdhdTimeOrganizer\logs`), single-instance mutex, tray startup. An explicit `[STAThread] Main`, never top-level statements: those can't carry the attribute, and on an MTA thread WinForms' clipboard and the grid's drop-down cells throw (`ProgramTests`) |
| `TrayApplicationContext.cs` | Tray icon and menu (incl. "Pause for…", "Quiet nudges for…", the today/now glance and the "map these apps" prompt); pulls status from the tracker on a UI timer, which also swaps the icon and feeds the upload notices and the pause reminder. Double-click never pauses: it opens the menu, resumes a pause, or signs in |
| `Services/SessionStartup.cs` | The tray's start-up order: start tracking, the config notice, restore the session, the sign-in form if none |
| `TrayIcons.cs`, `Services/TrayIconState.cs` | The three tray icons — normal, paused (greyed, pause bars), attention (amber dot: signed out or a poll error) — drawn once from the embedded icon and disposed on exit; and the **pure** choice between them |
| `LoginForm.cs`, `SettingsForm.cs`, `PrivacyForm.cs` | Sign-in (the browser by default; password + 2FA behind "Use a password instead"); settings editor; the user's ignore / hide-title rules and private-window handling |
| `OpenDialog.cs` | The one tray dialog open at a time: the same one comes to the front, another (or Exit) closes it first — see "Forms" |
| `AppName.cs`, `FormAccessibility.cs`, `ThemedTabControl.cs`, `HotkeyBox.cs` | The one display name; what the forms share for a screen reader, the keyboard and dark mode; Settings' tab control, which paints itself in dark mode; Settings' hotkey box, which records a press — see "Forms" |
| `Services/BrowserSignIn.cs` | **Pure** browser sign-in: PKCE (S256), state, the `/connect/tracker` URL, and whether a request reaching the listener is our redirect |
| `Services/LoopbackRedirectListener.cs`, `Services/BrowserSignInFlow.cs` | The loopback listener (`TcpListener` on `127.0.0.1`, free port, one redirect, the handler testable on a stream) and the run: listen → open the browser → wait → exchange |
| `Helpers/AutoStartHelper.cs` | "Start with Windows": the tracker's own `Run` entry (`AdhdTimeOrganizer.ActivityTracking.Desktop` — never `AdhdTimeOrganizer`, which the separate desktop app uses), Windows' `StartupApproved` verdict, repair of a moved exe, the installed build taking the entry over and the uninstaller removing it; an entry whose exe is gone reads as off; the registry sits behind `IAutoStartStore` so tests never touch it |
| `Services/AppVersion.cs` | The csproj's `<Version>` and the `X-Client-Version: desktop/<version>` header `ApiClient` puts on every request |
| `Services/UpdatePolicy.cs`, `Services/UpdateService.cs` | **Pure** update decisions (when to look, the tray's version line and restart item) and the Velopack side: check GitHub Releases, download, hand a waiting release to the updater |
| `scripts/release-tag.ps1`, `scripts/release.ps1`, `.github/workflows/release.yml` | Bump `<Version>`, commit and tag; publish self-contained, check the files, `vpk pack` with release notes (and upload on a `v*` tag; a manual run is a dry run) — see "Releasing" |
| `.github/workflows/ci.yml` | Tests and the Release build on every push to `main` and every pull request, read-only; `release.yml` runs it first |
| `Services/ActivityTrackerService.cs` | Poll loop (foreground changes as they happen, plus a poll for the rest of the desktop), send loop (drains the outbox), lock/suspend/session-end handling |
| `Services/SendRetryPolicy.cs` | **Pure** send-pass decisions: which window goes next, when a pass ends, which window is held back after repeated 5xx while others go, the loop's backoff and `Retry-After` |
| `Services/PollSchedule.cs` | **Pure** when the next poll is due; taking one moves the schedule on *before* the poll runs, so a poll that throws waits its interval instead of spinning |
| `Services/PollFailureLog.cs` | **Pure** what a failed poll writes to the log: the first failure in full, the same one again as a line every 10 min, a different one in full, one line on recovery |
| `Services/ActivityRecorder.cs` | **Pure** minute accounting: measured elapsed time, split at minute boundaries, gap cap, switch counts, the hold-back that idle backdating retracts from |
| `Services/ScreenState.cs` | **Pure** "what is on screen now": which observations a span is credited to, what counts as a switch, when idleness starts a backdate |
| `Services/WindowLimits.cs` | The server's validation rules, applied before a window is queued |
| `Services/WindowTitleNormalizer.cs` | Strips counters, unsaved markers and app-name suffixes from titles |
| `Services/OutboxStore.cs` | Finished windows as JSON files under `%LOCALAPPDATA%\…Desktop\outbox` until sent; a damaged one as `.json.bad` |
| `Services/ApiClient.cs` | Login, 2FA, token refresh, sign-out (and its revoke on the server), heartbeat (and its answer), the server-rules and mapping-coverage downloads, the start ramp's Start now and Not this one; `Classify` decides retry vs. drop per status code |
| `Services/RefreshPolicy.cs` | **Pure** refresh decisions: save / sign out / keep, whether an attempt left the token possibly rotated, how long to hold it back, when to refresh ahead of expiry |
| `Services/TodayTotal.cs` | Today's recorded foreground time on this PC, for the tray glance; saved to `today.json` |
| `Services/PrivacyFilter.cs` | Recording-time privacy: local rules and private browser windows → keep, hide the title, or drop |
| `Services/TrackerRules.cs` | Send-time privacy: the user's server rules (in memory) and the filter that drops entries an ignore rule wins |
| `Services/Matching/` | **Port of the server's matcher** (`PatternMatcher`, `MappingRuleSet`) — see "Rule matching" below |
| `Services/HyperfocusPolicy.cs` | **Pure** nudge decisions: stretches, breaks, app stretches, snooze / repeat / "not now", the break timer, and the `BreakReport`s of a break the user started |
| `Services/BreakReporter.cs` | Hands the server the break the user started (`POST …/desktop/break`): the latest report only, retried, in memory; **pure** `Classify` and `IsWorthSending` |
| `Services/DriftPolicy.cs` | **Pure** drift-nudge decisions over the server's per-minute plan verdicts (`MinuteVerdict`) |
| `Services/StartRampPolicy.cs` | **Pure** start-ramp decisions: offer a planned block at its start, from the heartbeat's plan (`PlanView`) |
| `Services/BlockEndPolicy.cs` | **Pure** block-end heads-up decisions: "Thesis ends in 5 min — next: Email at 11:30", from the same `PlanView` |
| `Services/AwayReturnPolicy.cs`, `Services/AwayReporter.cs`, `Models/AwayModels.cs` | **Pure** "Away 47 min — what was it?" decisions (which absences, which answers) and the delivery of an answer (`POST …/desktop/away`), retried in memory |
| `Services/ResumePolicy.cs` | **Pure** "Before the call: thesis.docx — back to it?" decisions (prompt 28): the in-memory history of windows in front, which interruptions count, which window is worth returning to, riding on the away question |
| `Services/ChimeSchedule.cs` | **Pure** time-chime decisions over the server's per-minute resolution, and which lines are chosen (`ChimeSettings`, `ChimeChoices`) |
| `Services/UploadHealthPolicy.cs` | **Pure** "is tracked time arriving?" decisions: signed out, stalled a day, windows the server refused → show / withdraw a notice |
| `Services/RecordingHealthPolicy.cs` | **Pure** "is recording itself working?" decisions: the poll failing, the poll loop silent, recordable time with nothing stored → show / withdraw a notice |
| `Services/UnmappedReviewPolicy.cs` | **Pure** evening-invite decisions: is the evening due / missed / handled, the invite's text from the server's answer; plus `UnmappedReviewStore` (the last handled evening, `unmapped-review.json`) |
| `Services/UnmappedReviewService.cs` | The send loop's evening tick: holds the server's evening moment, asks the server for today's unmapped time when it comes, hands the invite on |
| `Services/PauseKeepAlive.cs` | **Pure** when a paused tracker sends its empty heartbeat, and what that heartbeat is |
| `Services/PauseReminderPolicy.cs` | **Pure** "still paused" decisions: when a pause "until I resume" gets its "Tracking has been paused for 4 h" toast |
| `Services/QuietNudges.cs` | **Pure** "Quiet nudges for…": whether nudges are quiet by choice, when each choice ends, the tray's "Nudges quiet until 14:30" |
| `Services/CaptureQueue.cs`, `Services/CaptureDelivery.cs` | Quick capture: parked thoughts as JSON files under `%LOCALAPPDATA%\…Desktop\captures` (**pure** rules: trim, cut, what each answer means) and the send loop's tick that delivers them |
| `Services/StopNote.cs` | **Pure** "where I stopped" (prompt 27): what is queued, the block the tray offers it for, how a note is shown and cut, the box's "stopped at" text, what each answer means |
| `Services/CaptureFocus.cs`, `Services/HotkeyChord.cs` | **Pure** capture-box rules (where focus goes back, what the tracker credits while it is open, the plan line) and the hotkey as written in Settings ("Win+Alt+N") |
| `CaptureForm.cs`, `Native/GlobalHotkey.cs`, `Native/CaptureBoxHandles.cs` | The one-line capture box, the `RegisterHotKey` window that opens it, and the handles the poll loop reads to stand the box in for the work |
| `Services/MapWindow.cs`, `MapWindowForm.cs`, `Models/MapWindowModels.cs` | "This is…" (prompt 29): **pure** what is offered for the window in front, the rule each choice writes, the tray's line, the picker's order and search, what each answer means; the picker; the two wire models |
| `Services/DiagnosticsReport.cs` | **Pure** text of the tray's "Copy diagnostics" (state, settings as counts, scrubbed log tail) and the log-tail reader |
| `Services/NudgeService.cs` | Feeds polls to the policy, checks quiet conditions, shows and withdraws toasts, handles button presses |
| `Services/NudgeNotifier.cs`, `NudgeToast.cs` | Windows App SDK notifications: registration, toast text and buttons, parsing a press |
| `Native/` | P/Invoke (`Win32`, `MonitorHelper`), `ProcessInfoCache`, `AudioSessionHelper` (NAudio), `MicrophoneUsage` (registry: whether, and which apps), `ForegroundEvents` (the WinEvent hook) |
| `Models/` | Wire models (`ActivityModels.cs`, `TrackerRule.cs`, `ServerResolution.cs` — the heartbeat's answer, the coverage, today's unmapped time and the evening moment) and `AppConfig` (`%LOCALAPPDATA%\…Desktop\config.json`; `Load` answers a `ConfigLoad`, with `ConfigLimits`, the one range per number, and `LenientEnumConverter`) |
| `Services/JsonFile.cs` | Every state file's write (temp, flush to disk, move over) and read (read / missing / unreadable / could not open) |
| `AdhdTimeOrganizer.ActivityTracking.Desktop.Tests/` | xunit v3 tests, including `NativeSmokeTests` against the real machine |
