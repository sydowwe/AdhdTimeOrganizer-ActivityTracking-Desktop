# Breaks, "Away 47 min" and "Back to it"

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

- **A break the user started is said where they are** (prompt 10, servers from 2026-11-10). "Taking a break" starts the
  timer (`BreakTimerMinutes`). The phone may be where the break is spent, so:
  - **Back at the desk ends it, silently.** A poll that finds the user present, after one found them away (or a gap the
    poll loop didn't see), ends the break with no break-over toast and starts a new stretch. This holds before the timer's
    end and after it.
  - **At the timer's end the toast shows only to someone at the desk.** Someone away is the phone's to tell, so the toast
    is held. Their return ends the break without it. The break timer is not re-armed for a held break: the next poll decides.
  - **Reports.** Each change leaves a `BreakReport` (start, planned end, end) for `TakeBreakReport`: the press, "5 more
    minutes" (a later end), "I'm back", and the return. The toast itself is not an end, because "5 more minutes" may still
    follow.
  - **Delivery.** `NudgeService` hands each report to `BreakReporter`, which sends `POST /api/tracker/desktop/break`
    (`BreakRequest`, pinned as `breakRequest` in `DesktopTrackerWire.samples.json`). It keeps only the latest report, in
    memory, and retries it each minute (offline, 5xx, 401, 429). It drops the report on a 404 (an older server), a 403 or a
    400, and lets it go unsent 2 h past the planned end. It never touches the outbox or the heartbeat, so a server without
    the route costs one 404 per break and no minute.
  - **What is never reported.** A break the poll loop only *detects* (away for `BreakMinutes`) is not reported: the server
    reads it off the ledger. The tray's test toast makes believe a break ran and reports nothing.
  - The phone's side (android `BreakPolicy`) speaks only while the desk is idle. Decisions D10-1 to D10-3 are in the server
    repo's `review/androidTrackerPrompts/decisions.md`.
- **"Away 47 min — what was it?"** (`AwayReturnPolicy`, `NudgeKind.AwayReturn`, on by default, `AwayReturnEnabled`; prompt 23).
  The tracker sees the computer and nothing else, so a meeting elsewhere, lunch or a call is a hole in the day; the one moment
  the user still knows what filled it is when they sit back down.
  - **Which absences.** From the instant idle backdating takes back from (`ScreenState.Polled`'s answer, passed to `OnPoll`) —
    or, for a lock or a gap the poll loop didn't see (sleep, a hang), from the last poll that found the user present — to the
    first poll that finds them back; 15 min to 4 h (past that it was a night). A call is presence, as for every nudge. **Not
    asked**: a break the user started ("Taking a break" said what it was: `HyperfocusPolicy.InStartedBreak`, read before that
    policy sees the return), an absence a pause fell into (the tray's pause status calls `Forget`), anything before a restart.
  - **The answers.** The planned block that covered at least half of the absence — from the last heartbeat answer before it,
    its `planned` and `next`, since nothing is sent while the user is away — then up to two activities picked in Settings
    (`AwayAnswers`, id and name, from `GET /api/tracker/desktop/activities`, fetched when Settings opens), each activity once;
    then **Something else**, which opens `WebAppUrl/activity-history/manual?start=…&end=…` (UTC instants; the web app's form
    starts on its 5-minute grid and keeps the end). Closing the toast is "skip". An activity's name is a button label, which
    the SDK doesn't escape: `NudgeToast.AnswerLabel` escapes markup and cuts it to 32 characters. The press carries the
    answer's index (`NudgeActivation.Choice`).
  - **When.** At the return, to someone at the computer; held under the quiet conditions; **outside the gap between families**
    (a question, not a reproach) but only in a pass with no ramp, hyperfocus or drift toast, and before the block-end heads-up
    and the chime. One not shown within 30 min of the return is let go; a newer absence replaces a held one. An ordinary toast,
    `Expiration` 2 h after the return, and a press counts as long (`AwayReturnPolicy.AnswerFor`).
  - **What the server already knows** (decided 2026-11-24). Just before showing, `NudgeService` reads
    `GET /api/tracker/desktop/away?from=&to=` (`AwayKnown`, pinned as `awayKnown`) on the thread pool, at most 3 s
    (`AwayReadTimeout`), never on the poll loop. `AwayReturnPolicy.Consider` then settles the question **without a toast**
    when History already holds 75 % of the absence (a timer ran, phone time was mapped, it was logged), or puts the phone's
    time on it — "20 min on the phone: YouTube, Instagram" from a minute up. No answer (an older server's 404, offline, too
    slow) asks as before. The phone syncs about every 15 min, so its last minutes may be missing.
  - **Delivery.** `AwayReporter` sends `POST /api/tracker/desktop/away` `{ from, to, activityId }` (pinned as `awayRequest`, and
    the answer as `awayRecorded`, in `DesktopTrackerWire.samples.json`): oldest first, in memory, retried each minute
    (`BreakReporter.Classify`'s rule), let go a day after the absence. The server writes History through the attribution sink,
    so a retry or time the activity already holds adds nothing. Never the heartbeat or the outbox. State is in memory only;
    logs carry minutes and counts, never an activity's name.
- **"Before the call: thesis.docx — back to it?"** (`ResumePolicy`, `NudgeKind.Resume`, on by default, `ResumeEnabled` on the
  Nudges tab; prompt 28, ideas B2). An interruption costs less in its minutes than in the thread it breaks; the tracker saw
  what the user was in, so at the end of one it names that window, with a button that brings it back. **Client-only**: nothing
  new on the wire, nothing on disk.
  - **The history.** Each poll hands the nudges the window in front as credited (`PollResult.ForegroundHandle`, so the capture
    box and the tracker's own windows stand in for the one before them) with its title **after the local privacy rules**, and
    the processes this poll saw holding the microphone (`Observation.IsInCall`). Time goes to the window the previous poll found
    in front, only while someone was there and no gap went unseen; 4 h 30 is kept, in memory. A restart starts it empty, a
    pause forgets it (`Forget`, beside the away policy's).
  - **Which interruptions** (decided 2026-12-01): a **call** — the microphone held for ≥ 10 min (`MinCall`), from the first poll
    that found it held to the first that found it free; a locked screen says nothing about the microphone, so it neither starts
    nor ends one, and with the switch off the microphone isn't read for it. An **absence** the away question would ask about:
    `AwayReturnPolicy.Record` now returns the absence it closed (15 min – 4 h, not a started break), also with the away switch
    off. A **break the user started** from a nudge, from the poll that found it open to the one that found it over (read after
    the hyperfocus policy, which ends it on the return). Switch storms are not a trigger: prompt 07 measured them and closed unbuilt
    (2026-12-01) — on the owner's data a burst of switching over several apps is IDE + browser work, not a storm.
  - **Which window.** The most time in front in the 30 min before the interruption began (`Lookback`), at least 10 min in all
    (`MinStay`; a total, so a glance at the chat doesn't reset it), keyed by window **and** title — a browser keeps one window
    for every tab, so docs and YouTube in it are two stays. The interrupting app (the call's microphone holders) is left out.
    Only the longest: **closed** (`IsWindow` and the same process — a reused handle is not it) or **already back in front** →
    nothing is said. Nothing worth returning to clears a resume still held; a newer interruption replaces one.
  - **When.** At the end, to someone at the computer, held under the quiet conditions, let go 30 min after the end (`HoldFor`).
    Like the away question it keeps no gap to the families and waits for a pass with no ramp, hyperfocus, drift or away toast,
    before the block-end heads-up and the chime. **The start ramp wins**: within the gap after a ramp, a resume waiting is
    dropped (`BlockStarting`) — the ramp sends the user somewhere new.
  - **After an absence it rides on the away question** (one toast on return): a third line "Before you left: thesis.docx (Word),
    25 min" and a fifth button "Open thesis.docx" (`NudgeResponse.BackToIt` on the away question's kind and id), which skips the
    question. A press can't both answer and go back: answering leaves the window to the user. When the server settles the
    question without a toast (`Consider` → null), the window gets its own toast (`Detach`); with the away switch off, its own
    from the start.
  - **Its own toast**: "Before the call / the break: thesis.docx" over "Word, 25 min. One click brings it back.", long on screen,
    **Back to it** · **Not now** · **Turn off** (switches off only this), `Expiration` 30 min (`AnswerFor`). A hidden title — or
    one that only repeats the app's name — is named by the app alone ("Before the call: Firefox"); a long title is cut to 60.
    The drift toast's "Back to it" only closes it; this one brings a window.
  - **Bringing it back**: on the UI thread, the window checked again, `Win32.BringBack` (restores a minimised window, then
    `BringToFront`, which borrows the front thread's input when Windows' foreground lock refuses a toast button). Logs carry
    the trigger and minutes, and whether the window came — never a title or an app. `NudgeService` takes the microphone, the
    "still open" check and the bringing as delegates, so `NudgeServiceTests` touch none of them for real.
