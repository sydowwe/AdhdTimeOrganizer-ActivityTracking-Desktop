# AdhdTimeOrganizer.ActivityTracking.Desktop

The Windows tray tracker that records which windows the user has in front of them and sends one
**minute window** per minute to the AdhdTimeOrganizer server
(`POST /api/tracker/desktop/heartbeat`). WinForms, .NET 10, no DI container.

The server is the sibling repo `../AdhdTimeOrganizer` (Tracking slice:
`AdhdTimeOrganizer.Tracking/`, start with its `docs/summary.md`). Ideas for what to build next are in
`../AdhdTimeOrganizer/review/desktopTrackerPrompts/desktop-tracker-ideas.md`.

## Read before you edit

This file holds what every task needs. The full rules, with their reasons and decisions, are in `docs/claude/`. **Read the file
for the area you're about to touch before you edit it**: most of these rules fail without an error when broken. A reference to
a section of `CLAUDE.md` (in a comment, a script or a prompt) means the section in this table.

| You're about to touch… | Read | Sections in it |
|---|---|---|
| anything you can't place: the full file-by-file map | `docs/claude/layout.md` | *Layout* |
| what goes over the wire, `ApiClient`, `WindowLimits`, rule matching (`Services/Matching/`), the wire samples, browser sign-in | `docs/claude/wire-contract.md` | *The wire contract* |
| `ActivityRecorder`, `ScreenState`, idleness, the poll, P/Invoke, `ForegroundEvents` | `docs/claude/time-accounting.md` | *Time accounting*, *Native code* |
| the outbox, state files, `config.json`, the send loop, token refresh, sign-out, exit | `docs/claude/durability.md` | *Durability and threads* |
| any nudge or toast: the shared rules, quiet conditions, the gap between families, today's total, the Windows App SDK | `docs/claude/nudges.md` | *Nudges and notifications* |
| hyperfocus breaks, the away question, "Back to it" (`ResumePolicy`) | `docs/claude/nudge-breaks.md` (and `nudges.md`) | *Nudges and notifications* |
| drift nudges, the start ramp, the block-end heads-up | `docs/claude/nudge-planner.md` (and `nudges.md`) | *Nudges and notifications* |
| the time chime | `docs/claude/time-chime.md` (and `nudges.md`) | *Nudges and notifications* |
| upload and recording notices, the pause reminder, tray icons, double-click | `docs/claude/health-notices.md` | *Nudges and notifications* |
| the evening review, "This is…" | `docs/claude/mapping.md` | *The evening review of unmapped time*, *This is… (map the window in front)* |
| quick capture, the capture box, hotkeys, stop notes | `docs/claude/capture.md` | *Quick capture*, *Where I stopped* |
| any form or dialog, names people see, dark mode, accessibility | `docs/claude/forms.md` | *Forms* |
| local rules, private windows, pausing | `docs/claude/privacy.md` | *Privacy before upload* |
| the installer, updates, `Run` entry, CI, package versions, cutting a release | `docs/claude/releasing.md` | *Releasing* |

**Keeping this file short:** it loads into every session. A new feature's rules go in its `docs/claude/` file (a new file gets a
row above, and new source files a row in `layout.md`). Only a rule that applies to every task belongs here.

## Layout

- `AdhdTimeOrganizer.ActivityTracking.Desktop/` — the app. `Program.cs` and `TrayApplicationContext.cs` start it; the forms sit
  beside them.
  - `Services/` — the poll and send loops (`ActivityTrackerService`), `ApiClient`, the stores, and the **pure** policies: one
    class per decision, no clock, no Win32, no toasts.
  - `Services/Matching/` — the port of the server's rule matcher.
  - `Native/` — P/Invoke, the WinEvent hook, the global hotkey, audio and microphone.
  - `Models/` — wire models and `AppConfig`.
- `AdhdTimeOrganizer.ActivityTracking.Desktop.Tests/` — xunit v3 tests, including `NativeSmokeTests` against the real machine.
- `scripts/`, `.github/workflows/` — tests, releases, CI.

## Building and testing — always through `scripts/test.ps1`

```powershell
./scripts/test.ps1                                   # build + run all tests
./scripts/test.ps1 -Class '*OutboxStoreTests'        # comma-separated, xunit wildcard syntax
./scripts/test.ps1 -NotTrait 'Needs=Desktop'         # what CI runs: everything a build runner can
./scripts/test.ps1 -BuildOnly                        # compile check, Debug and Release
```

`-Class`, `-Method` and `-Trait` include; `-NotClass` and `-NotTrait` exclude.

- It builds into `artifacts-cli/` (gitignored). The user usually has the tracker **running from
  `bin/`** or open in Rider, so a plain `dotnet build` fails with `MSB3021 … being used by another
  process` even though the code compiled.
- `dotnet test` is not used; the test project is an xunit v3 executable and the script runs it.
- **Tests never touch the user's real files, notifications or network.** Give every `AppConfig` a temp `FilePath`
  (anything that signs in, refreshes a token or turns a nudge off calls `Save()`); pass `ApiClient` a fake
  `HttpMessageHandler`; build `NudgeService` through its internal constructor with a fake `INudgeNotifier`, a
  browser stand-in and a temp drift-state path; put `OutboxStore` and `TodayTotal` in a temp folder.
  `NudgeServiceTests` and `SendLoopTests` show the shape.
- **Wait on something observable, never a fixed sleep.** To assert the send loop did *not* do something, wait for a whole
  pass since the request (`SendLoopTests.SendAndWaitForAWholePass`, on `ActivityTrackerService.SendPassesStarted` /
  `SendPassesFinished`). Pass `TestContext.Current.CancellationToken` to anything that takes a token (xUnit1051 is a
  warning, and warnings fail CI).
- `-BuildOnly` also builds Release: `AppConfig.ApiBaseUrl` defaults to `localhost` under `#if DEBUG`
  and to production otherwise, so Release is a different compile.
- The build is architecture-specific (the Windows App SDK is self-contained; see `docs/claude/nudges.md`): the exe lands in
  `bin/Debug/net10.0-windows10.0.19041.0/win-x64/`, not `bin/Debug/net10.0-windows/`. The default RID is
  the building SDK's; `-r win-arm64` cross-builds.
- **Don't launch the app to "try it" without asking.** It shares the single-instance mutex and
  `config.json` with the tracker the user actually runs, and the first run of a newer build migrates the
  saved token, so an older build afterwards has to sign in again.

## Rules that hold everywhere

The short form. Each is explained, with its exceptions, in the file named.

**The wire** (`wire-contract.md`)
- A refused heartbeat is a lost minute: every server bound is mirrored in `WindowLimits` and applied before a window is queued.
  When the server's validator changes, change `WindowLimits` with it.
- Never send null or a blank title, and never change a process name or the title normalization in passing: users' rules match on
  them.
- What a window maps to, and whether it is on plan, is the server's answer. The matcher port only decides drop or keep.
- A wire or matcher change starts on the server. The wire samples and the matcher vectors are identical copies in both repos,
  never edited only here.
- The tracker meets older servers: a missing field or a 404 is "no answer", never a failure.

**Time and state** (`time-accounting.md`, `durability.md`)
- Policies, `ActivityRecorder` and `ScreenState` stay pure: pass the time, the measurements and the outcomes in. Credit measured
  elapsed time, never the configured interval.
- Every finished window is in the outbox on disk before anything tries to send it. No in-memory-only queue.
- Every state file goes through `JsonFile`. A file that can't be read is set aside, never overwritten or silently defaulted.
- A new config enum or number gets `LenientEnumConverter` or a `ConfigLimits` range, and stays out of "Copy diagnostics" until
  someone decides it is safe.
- **Never touch WinForms objects from the poll or send loop.** That once ended tracking silently. WinEvent hooks and hotkeys are
  installed and removed on the UI thread.
- Only the server refusing the refresh token (400/401/403) ends a session. A refresh whose answer may be lost is not sent again
  for 6 s.
- A wrong P/Invoke signature fails silently: every new native call gets a `NativeSmokeTests` case.

**What the user sees** (`nudges.md`, `forms.md`, `releasing.md`)
- A nudge is decided on the client, is held by quiet conditions rather than dropped (the chime skips), and "Turn off" switches off
  only its own kind.
- Forms are laid out by panels, every field has an accessible name, and colours come from the system. The owner checks each
  changed form at 100 % and 150 % and in dark mode before it is committed.
- Never rename the exe, assembly, package id, `Run` entry, mutex or data folders.
- Deploy the server before a client build that relies on a server change. A warning fails CI. Commit a changed
  `packages.lock.json` with the package change.

### Privacy and logging
- No email, name or other personal data in logs. Log files outlive an account deletion. Ids, process
  names and status codes are fine. Window titles and paths are personal; don't log them either. A server's answer body
  can quote them: the heartbeat logs only a refusal's, cut to 300 characters, never a 5xx's (`ApiClient.BodyWorthLogging`);
  the other routes log none.
- "Copy diagnostics" (tray) goes into bug reports, so `DiagnosticsReport` reads `AppConfig` field by field, never
  serializes it: no token, rules as counts, the poll error as how long it has failed and "see the log", and the log tail has the profile folder and
  e-mail-looking text masked. A new config field stays out of the report until someone decides it is safe;
  `DiagnosticsReportTests` plants a token, rule patterns and a title and asserts none comes out. The logger holds today's
  file open, so the tail is read with `FileShare.ReadWrite`.
- The refresh token is DPAPI-encrypted in `config.json` (`ProtectedRefreshToken`). Never write it in plain
  text.

## Shell

This is a Windows machine: use PowerShell. Never round-trip a file through the shell
(`Get-Content | Set-Content` and the like); edit files with the editor tools.
