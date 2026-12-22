# Quick capture and "Where I stopped"

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Quick capture
- **Why:** a stray thought mid-focus either derails the block or is lost. **Win+Alt+N** (the default, `HotkeyChord.Default`;
  `AppConfig.CaptureHotkey`, empty = off), the tray's "Capture a thought…" or a drift toast's **Capture a thought** opens a
  one-line box: Enter parks it, Esc cancels, and the keyboard goes back to the window that had it. The thought becomes a
  to-do on the user's capture list ("Inbox" unless the web app's To-do settings point elsewhere).
- **The route is shared with the phone**: `POST /api/tracker/capture` (servers from 2026-11-08), `{ "text": … }` only — the
  phone's share sheet also sends `url`, the desktop never has one. Pinned by `captureRequest` / `captured` in
  `DesktopTrackerWire.samples.json` like the other answers. The server makes the item (`ITodoCaptureSink`); the tracker reads
  no to-dos and decides nothing about them.
- **Never lost, never logged.** The box hands the text to `ActivityTrackerService.Capture`, which writes a file to
  `CaptureQueue` before anything sends it; paused, offline and signed out it waits there. The send loop delivers captures
  first in each pass (`CaptureDelivery`), oldest first, stopping at the first that must wait. Only a 2xx removes a file; a
  400/413/422 keeps it as refused and never sends it again, and the tray shows a count of them in an item of its own ("1 thought
  the server refused — open folder", which opens `captures\`); an unreadable file is skipped, **never deleted or renamed** (unlike the
  outbox's, which goes to `.bad` — it may be the only copy of a thought), and logged once until it changes. The tray reads the
  queue's `Summary` every 2 s on the UI thread, so `CaptureQueue` keeps each file as last read and parses it again only when its
  write time or length changed — the user may delete or mend files in the folder. A 404 (a server from before the route) or 409 `noPriority` holds the
  whole queue `CaptureQueue.HoldFor` (30 min), and the tray item says why; a new capture asks at once. Text is cut to the
  server's 10 000 characters before queuing. Logs carry capture ids and lengths, **never the text** — and not the server's
  answer body either, which can quote it.
- **The box is not a window the user went to.** `CaptureForm` is a tool window (no taskbar button, not in Alt-Tab, and so
  never one of `MonitorHelper`'s background windows). Before it can come to the front it publishes itself and the window it
  returns to in `CaptureBoxHandles`, and the poll loop credits that window instead (`ForegroundAsCredited` →
  `CaptureFocus.StandIn`): parking a thought is neither a switch nor time of its own. With nowhere to return to it credits
  nothing in front.
- **No window of the tracker's own is recorded** (review L16, seen on the PC 2026-11-24: the tray's menu and Settings were
  credited to `AdhdTimeOrganizer`, 41 s and 14 switches in one minute). In front, the menu, Settings, Privacy and the sign-in
  form stand for the newest real window of another process before them (`ForegroundEvents.RecentForeignForegrounds`, the same
  pick as a tray click's capture box), so a look at the menu is neither a switch nor time of its own; with none, nothing is
  in front. Behind, they are skipped among the background windows. The taskbar click that opens the menu is still the
  taskbar's own foreground change.
- **Focus.** The return target is the foreground at the hotkey or toast press, else the newest of the last four other
  processes' foreground windows that is still a real window (`ForegroundEvents.RecentForeignForegrounds`, filled by the
  WinEvent hook — a tray click's own foreground is the taskbar and then the menu; empty while paused). Windows lets a
  process take the foreground only right after the user spoke to it: the hotkey does, a toast button may not, so
  `Win32.BringToFront` falls back to borrowing the front thread's input (`AttachThreadInput`) for the one call. Clicking away
  from an empty box closes it; from a typed one, it stays. Exit parks what was typed.
- **The hotkey** is `Native/GlobalHotkey`, a message-only window created, registered and disposed **on the UI thread** like
  `ForegroundEvents` (`WM_HOTKEY` comes through its message loop). A chord another app holds is `Taken`: said in the tray
  item ("Win+Alt+N is used by another app") and, at start or after a change in Settings, a balloon. `NativeSmokeTests` pins
  the registration, the "taken" answer, and that the default is free on the machine the tests run on.
- **The plan line** ("Thesis until 11:30 — park it and get back") comes from the newest resolved minute while it is
  `DriftPolicy.FreshFor` old at most — a started block before a merely planned one — and is absent otherwise.
- **The drift toast's fifth button** (the most a toast takes) opens the box and settles the block like Back to it
  (`NudgeResponse.Capture`).

## Where I stopped
- **Why** (prompt 27, ideas B1): what is lost between two blocks of the same activity is the thread — the first minutes of the
  next one go to working out where things were. One line typed as a block ends, shown when the next one starts, removes most
  of that.
- **Where it is written.** The block-end heads-up's **Note where I stopped** (`NudgeResponse.NoteStop`, which also counts as
  its OK) and the tray's **Note where I stopped on Thesis…**, shown while a fresh minute names a block covering now
  (`StopNote.CurrentBlock`, the capture box's plan-line pick). Both open **the capture box in "stopped at" mode**
  (`StopNote.Box`: its own title and question, the last note under it, 200 characters). A press on the heads-up writes for
  that toast's block (`BlockEndPolicy.NoteTarget`), even once the toast was withdrawn — the user is leaving that block either
  way — and never for an older toast's. The test toast's made-up block (negative id) opens the box and queues nothing
  (`StopNote.CanWrite`). Not on the drift toast: it has five buttons, and drift is mid-block.
- **Delivery** is the capture queue's (`CaptureQueue.AddStopNote`, `CaptureKind.StopNote`, a `kind` and `plannerTaskId` in the
  file; a file without `kind` is a thought, as every file from before was). On disk first, so paused, offline, signed out and a
  restart lose nothing; `ApiClient.SendQueuedAsync` sends it to `POST /api/tracker/stop-note` (pinned as `stopNoteRequest`).
  Text folded to one line and cut to 200 (`StopNote.Prepare`), the server's bound. **404 `noBlock`** (`stopNoteRefused`) is a
  block deleted while the note waited: kept on disk as refused, never sent again. A **bare 404** is a server from before the
  route, and **holds only stop notes** for `CaptureQueue.HoldFor` (`CaptureDelivery` holds per kind), so thoughts behind it
  still go. The tray's capture counts include stop notes.
- **Where it is shown.** The server decides which note a block carries (`lastStopNote` on the heartbeat's `planned` / `next`:
  same activity, 14 days, the to-do item's first, never the block's own). The start ramp leads its body with it — "Last time:
  section 3.2. 45 min planned. Start the timer?" — cut at a word to 60 characters (`StopNote.Shorten`), since the ramp is a
  reminder toast. The ramp often stays quiet (the block already started, on plan, announced by the heads-up, a timer running),
  so the tray shows it too while the block covers now: "Thesis · last time: section 3.2", a disabled line under the item. The
  web app shows it on the planner block and on home's now bar.
- **Never logged**: logs carry the block id, the capture id and the length.
- **Settings' hotkey box records a press** (`HotkeyBox`, `HotkeyChord.FromKeys`): a key with Ctrl, Alt or Win is written as
  the chord, anything else is typed. A chord already registered never reaches it, so the current hotkey can't be "pressed"
  there while this build holds it.
