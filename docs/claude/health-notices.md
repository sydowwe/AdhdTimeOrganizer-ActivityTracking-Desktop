# Upload and recording notices, and looking paused

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

- **Upload notices are not nudges** (`UploadHealthPolicy`, toast kind `NudgeKind.UploadHealth`, switch
  `UploadNoticesEnabled`). Three problems, one toast at a time, in this order: signed out (minutes waiting for 10 min —
  it replaced the old "signed out" balloon), stalled (the **oldest unsent minute** is a day old and stays so for 10 min),
  dropped (3+ windows refused since the last notice). A stall is measured by `OutboxStore.Summary().OldestStartUtc`, never
  by `LastSentUtc`: the outbox is on disk, "last sent" is not. The 10 min (`StallGrace`) are for a PC waking from a long
  sleep: its backlog is days old before anything has tried to send it. They are fed by the tray's 2 s timer (`NudgeService.OnUploadStatus`), not
  the poll loop, so they keep running through a pause — the policy itself shows nothing while paused. No quiet
  conditions (Windows holds toasts itself). Once per episode, again at most daily, withdrawn when the condition clears;
  a dropped-windows toast is not withdrawn (those minutes are gone) and leaves on exit. **Why minutes wait** comes from the
  last heartbeat's status code (`TrackerStatus.LastStatusCode`, `UploadHealthPolicy.WhyWaiting`): "offline" only when there was
  no answer; a 403 reads "the server refuses this account (403)" in the tray and in the stalled toast, which says "Check the
  connection" only when offline (review L2). State is in memory: a restart
  while still stalled shows the notice again. Counts and durations only in the text and the log. "Turn off" on one
  switches off only these, and a nudge's "Turn off" leaves them on.
- **Recording notices** (prompt 25; `RecordingHealthPolicy`, toast kind `NudgeKind.RecordingHealth`, the same switch
  `UploadNoticesEnabled`). The upload notices watch the send side only; a poll loop failing on every pass showed nothing but
  "Error:" in the tooltip, and a dead poll loop once ended tracking without a word. Three problems, one toast at a time, in
  this order: **the poll failing** for 10 min (T; `TrackerStatus.PollFailingSinceUtc`, set by the first failed pass and
  cleared only by a poll that completes — a pass that only handled a window switch proves nothing); **the poll loop silent**,
  no poll completed for 5 min with no failure to say why, held 1 min more (a PC waking finds the last poll hours old until the
  loop's next pass; `LastPollUtc`, stamped at start too); **nothing stored** — 30 min (U) of *recordable* time with no window
  queued (`UnrecordedFor`: time `Credit` gave to a non-empty observation list within the credited gap, reset by `Queue`). Only
  what the user's own local rules let through counts, so someone working in ignored apps never trips it; server rules drop
  windows after they are queued and don't matter (T, U and this decided 2026-11-23). Fed by the tray's 2 s timer with the
  idle time read there (`Win32.GetIdleTime`), never from the poll loop, whose health is the question; shown only to someone at
  the computer (input within a minute, unlocked), nothing while paused, no quiet conditions. Once per episode, again at most
  daily, withdrawn when it clears; its own toast tag, so it never replaces an upload notice. **Open log folder** and **Turn
  off these notices** (which removes both kinds). Durations only. "Copy diagnostics" says how long the poll has been failing,
  when it last completed and the unstored minutes — never the error's text, which can carry a path.
- **A paused tracker must look paused** (prompt 16, review M1). The installed tracker's log had nine "until I resume"
  pauses in two days, every one undone within seconds: double-click was being used as "open".
  - **Double-click never stops recording.** Signed out it signs in; paused it resumes (the start-up balloon says so);
    otherwise it opens the right-click menu, through `NotifyIcon`'s private `ShowContextMenu` so a click elsewhere closes
    it (`TrayStateTests` pins that the method exists; without it a plain `Show` still opens the menu). "Pause Tracking" in
    the menu still pauses until resumed.
  - **The icon shows the state** (`TrayIconStates.For`): paused wins; then signed out or a poll error is "attention" — signed
    out still records, so it must not look paused; locked is normal. Three icons, drawn once (`TrayIcons`, each a PNG
    inside a one-image ICO so the `Icon` owns its handle), swapped only by `RefreshStatus` when the state changes,
    disposed on exit after the `NotifyIcon`.
  - **"Still paused" reminder** (`PauseReminderPolicy`, toast kind `NudgeKind.PauseReminder`, switch `PauseRemindersEnabled`,
    on by default). Only for a pause "until I resume" — a timed one ends by itself. "Tracking has been paused for 4 h"
    once it is 3 h old, then at most every 6 h, with **Resume** and **Keep paused** (which only closes it). Each waits for
    input within the last minute (`Win32.GetIdleTime`, passed in): a toast to an empty desk is buried by morning, so there
    is no night window. Fed by the tray's 2 s timer (`NudgeService.OnPauseStatus`) because the poll loop is stopped; not a
    nudge, so no quiet conditions. Withdrawn when the pause ends, turns timed, or the switch goes off.
  - **Its age outlives a restart**: `Pause` saves `PausedSinceUtc` beside `PausedUntilUtc` (a new end for a pause in force
    keeps it), `Resume` clears both. A config from before it has none, and the pause counts from when the policy first
    sees it. The reminder's own clock is in memory; the start-up "paused" balloon counts as a reminder
    (`OnPauseAnnounced`), so a restart doesn't add a toast. "Copy diagnostics" says `Pause reminders: on/off` and how long
    the pause has lasted.
