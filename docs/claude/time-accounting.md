# Time accounting and native code

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Time accounting
- All of it lives in `ActivityRecorder` and `ScreenState`, which have no clock and no Win32, so they're
  unit-testable. Keep it that way: the service passes `DateTime.UtcNow` and the measured elapsed time in.
- Credit **measured** elapsed time, never the configured interval. A gap longer than `MaxCreditedGap`
  (sleep, a hang) credits nothing.
- **The foreground is followed from events, everything else is polled.** `ForegroundEvents` (a WinEvent hook on
  foreground changes, and on title changes of the foreground process only) wakes the poll loop the moment the window
  in front changes; the poll (`PollIntervalMs`, 5 s by default) covers idleness, background windows, sound and the
  microphone. Each span is credited to what was on screen **during** it — the state set by the last change or poll —
  so a span ends exactly where the window changed. The hook needs the UI thread (see "Native code"); if it can't be
  set, the poll alone still records, only less precisely.
- The state holds at most one non-background observation, and each process (name + path) is observed at most once at
  a time — a window coming to the front drops its own background observation. That's what keeps entries within the
  60-second rules without clamping.
- **A switch** is the entry in front changing: another window, or another (normalized) title of the same one. It is
  counted once, in the minute it happened (`SwitchCount`, sent on every entry — a measured zero is not the server's
  "unknown"). Coming back to the same window from idle or a lock is not one; a window that may not be recorded still
  is something in front, so switching back from it counts.
- **Idle backdating.** Idleness is noticed only once the threshold has run out, and those seconds were credited as if
  someone were there. The first poll that finds the user gone retracts everything after the last input (or after the
  last poll that found them present by sound — passive presence stays credited). It works because credited time is
  **held back** for `IdleThresholdSeconds` + one credited gap before it is committed to its minute, so a minute window
  closes that long after its end, and nothing already queued or sent is ever touched. Flush (exit, suspend) commits
  early and can close two windows. A locked screen is not idleness and takes nothing back.
  - The hold-back is **capped at 50 s** (`MaxHoldBack`): the tray's "now" and the drift nudge only use a minute
    younger than `DriftPolicy.FreshFor`, and a later window would arrive too old for them. A longer idle threshold is
    backdated only that far. Lengthen one and you must re-check the other. Settings still offers up to 600 s (reading without
    input is a reason for a long one) and its hint says the real figure — the cap less one credited gap, 35 s at the default
    poll (`ActivityTrackerService.FullyTakenBackSeconds`, `SettingsForm.IdleHint`; review L3, decided 2026-11-23).
- Idle = no input for `IdleThresholdSeconds`, unless the **foreground** window is audibly playing
  (`IsPassivelyPresent`), up to `MaxPassiveIdleMinutes`. Fullscreen alone deliberately doesn't count:
  a paused fullscreen video looks like a watched one. A locked session records nothing.

## Native code
- `[LibraryImport]` with `StringMarshalling.Utf16` for anything taking `char[]`. Enumeration callbacks
  are `[UnmanagedCallersOnly]` and only append a handle. Do the managed work after the enumeration
  returns.
- Process info comes from `ProcessInfoCache` (`QueryFullProcessImageName` on a limited handle, keyed by
  pid + creation time). `Process.MainModule` fails on elevated processes and is slow, so don't
  reintroduce it.
- A wrong P/Invoke signature compiles and fails silently at runtime. Add a case to `NativeSmokeTests`
  for any new native call. Give it `[Trait("Needs", "Desktop")]` if it needs a signed-in desktop (a monitor, an audio
  device, a hotkey, a WinEvent hook): CI runs every case without that trait, on a runner that has none of those.
- **`ForegroundEvents` is installed and removed on the UI thread** (`Start`, `Stop`, `Dispose`): an out-of-context
  WinEvent hook is delivered through the setting thread's message loop, and only that thread may remove it. The
  callback is `[UnmanagedCallersOnly]` and static (WinEvent callbacks carry no context), stamps a `Stopwatch`
  timestamp, queues, and returns; the one other thing it does is move the title-change hook to the new foreground
  process — hooked system-wide, every accessible-name change on the machine would be a message on the UI thread.
- A packaged app is named in the microphone's consent store by its **package family name**, read per process with
  `GetPackageFamilyName` on the limited handle (`ProcessInfo.PackageFamilyName`); a desktop app by its path.
