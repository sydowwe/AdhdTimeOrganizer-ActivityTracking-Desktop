# Nudges: the shared rules

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Nudges and notifications
- Nudges are **client-side**: their decisions never involve the server. A nudge sends four things: the start ramp's
  Start now and Not this one (`nudge-planner.md`), the break the user started and an answered away question (`nudge-breaks.md`). The policies live in `HyperfocusPolicy`, `DriftPolicy`, `StartRampPolicy`, `BlockEndPolicy`, `AwayReturnPolicy` and `ChimeSchedule`, pure like
  `ActivityRecorder` — keep clocks, Win32 and toasts out of them.
- The three families keep `HyperfocusPolicy.MinGapBetweenKinds` (10 min) apart: a nudge due within it of another
  family's is held like under a quiet condition, never dropped by it. The start ramp is evaluated first (a block's start
  doesn't come again). The break-over nudge, the away question, the resume, the block-end heads-up and the time chime are exempt.
- Today's total and its top-5 breakdown (`TodayTotal`, `today.json`) count a window **once, when settled**: the total
  at queue time less what was never stored, the breakdown from the heartbeat's answer. The breakdown is the tray
  glance's submenu, not a left-click flyout — a single click is half of every double-click, which opens the menu.
- **"Quiet nudges for…"** (prompt 25; `QuietNudges`, `AppConfig.NudgesQuietUntilUtc`): 30 min, 1 h, until tomorrow morning
  (the next 06:00, the same as a pause's) or until turned back on — toasts off, **recording on**, where a pause would lose the
  hour's record. Saved like `PausedUntilUtc` (written only while set), so a restart keeps it; the tray's timer clears one that
  has run out. It is one more quiet condition, the first `NudgeService.IsQuiet` asks: a due ramp, hyperfocus or drift nudge is
  held and shows when the quiet ends **only if still true** — each family re-checks itself (stretch still running, still off
  plan in a block not over, ≥ 10 min of the block left), so there is no staleness cut-off (decided 2026-11-23). A chime mark is
  skipped. The **evening review is held** too, inside its own 3 h window, and missed past it (decided 2026-11-23). The
  break-over toast, the upload and recording notices and the "still paused" reminder ignore it. The tray says it in the status
  line and tooltip ("Tracking · nudges quiet until 14:30") and the submenu's title; **no icon of its own** — prompt 16 kept the
  icon to three looks, a fourth not being told apart at 16 px. "Copy diagnostics" says it on the "Quiet while" line.
- Nudges are fed by the poll loop, so pausing tracking pauses them. A paused, asleep or hung gap as long as a
  break counts as a break.
- A call (any app holding the microphone) counts as presence **for nudges only**. It must not change what
  the tracker credits; passive presence stays the only idle exception there. What the tracker does with a call is
  mark it: the mic-holding app's entry carries `IsInCall`, and the app is observed as a background window (like an
  audio-playing one) so a muted, hidden call app still has an entry to carry it. It is credited active time only while
  it was really in front.
- Quiet conditions hold a due nudge until they end; they never drop it. So does absence for the stretch and app-stretch
  nudges: one due while the last poll found nobody waits for the first poll that finds the user back (review L7). "Full screen" means
  `SHQueryUserNotificationState`, Windows' own definition. A rectangle check also catches a maximised
  window behind an auto-hiding taskbar, and the desktop. The break-over nudge ignores quiet conditions
  and the off switch, because the user set it. It does not ignore absence: it shows only to someone at the desk (prompt 10).
- Notifications use the **Windows App SDK, unpackaged and self-contained** (`Microsoft.WindowsAppSDK.Foundation`
  only; the metapackage adds ~100 MB of WinUI/AI/ML). Three things break it silently or at runtime only:
  - SDK 2.x self-contained omits `Microsoft.WindowsAppRuntime.Insights.Resource.dll`, and `Register` throws
    without it. A target in the csproj extracts it from the runtime MSIX; `NativeSmokeTests` checks it's
    deployed. Remove the target when a newer SDK ships the file.
  - `Register` takes the icon as a **file**: `timeorganizer-icon.ico` is copied to the output as well as
    embedded.
  - The builder doesn't escape **button labels**: an ASCII apostrophe makes `BuildNotification` throw.
    `NudgeToast.Button` swaps it for `’`; `NudgeToastTests` builds every kind and parses the XML.
- Button presses arrive on a thread-pool thread and are posted to the UI thread ("Turn off" saves the
  config). On exit every toast is removed and the app unregistered, so a stale toast can't relaunch it.
