# Drift, start ramp and block-end heads-up

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

- **Drift nudges** are fed from the **send** loop, a minute at a time, with the server's verdicts; the policy only
  counts them. Off by default, ≥ 10 min, one per planned block ("Snooze" asks for exactly one more after 30 min).
  Unmapped and ignored minutes neither count nor reset — never treat "unmapped" as off-plan. A minute older than 3
  minutes when sent (an outbox backlog) is skipped: it says nothing about now. Toast ids are counted per policy, so a
  toast carries its `kind` and `NudgeService` routes a press by kind first; "Turn off" switches off only the kind it
  was pressed on. A booked appointment (`isFixed`, since 2026-12-26: Health's, or a Life admin paperwork's) is not watched; the
  user's own block beside one is. The time chime still leaves an appointment to this nudge, so it stays silent there while
  drift nudges are on. "Switch plan" opens `WebAppUrl` + `/day-planner` — `WebAppUrl` is its own setting because in
  development the web app is not on the API's origin.
- The drift policy's state is saved to `drift.json` after each minute and each answer, so a restart mid-block neither
  repeats the block's nudge nor loses the streak or a snooze. The hyperfocus policy keeps no such file.
- **The start ramp** (`StartRampPolicy`, `NudgeKind.StartRamp`, on by default, its own Settings switch
  `StartRampEnabled`) helps with *starting*.
  - **When.** At a planned block's start, while someone is at the computer (a poll found them present within the last
    minute): "Thesis starts now (until 11:30) · 45 min planned. Start the timer?" — led by "Last time: section 3.2." when
    the block carries a stop note (prompt 27, "Where I stopped" below). It is fed by the send loop with the
    heartbeat's plan (`PlanView`: `planned`, `next`, `timerRunning`, the minute's verdict), trusted for 3 minutes like a
    drift minute; it fires from the poll loop.
  - **Which blocks.** `StartRampBlocks`, a Settings choice: Every block / All but Optional (default) / Critical only, from
    the heartbeat's `isOptional` / `isCritical` (server-computed, the phone's rule and default, since 2026-11-08). A block left
    out isn't settled, so widening the choice mid-block asks about it. A server without the flags reads every block as
    neither, so "Critical only" stays quiet against it. **Never a booked appointment** (`isFixed`, the phone's rule, owner
    2026-12-26), whatever the choice: only its own reminder speaks about it.
  - **Late.** "Started 20 min ago", but only while ≥ 10 min are left; a block nearly over is settled without a word.
  - **Skipped** when the block is `inProgress` or the minute was on plan. **Held** while a countdown, pomodoro or
    stopwatch runs (`timerRunning`; a paused one has no alarm rows, so the server can't see it), under the quiet conditions,
    and within the gap to the other families. A server from before 2026-10-19 sends no `timerRunning`, so the ramp stays
    quiet against it.
  - **Asks once per block.** A *reminder* toast (stays until answered).
    - **Start now** does two things side by side. It calls `POST …/tracker/desktop/start-block` (the block goes in progress
      in the planner, so the start counts even if the browser never gets there). It also opens
      `WebAppUrl/?track=<plannerTaskId>`, which the web app's home turns into the block's countdown, already running. The
      timer itself lives only in the browser: there is no server timer to start.
    - **In 2 minutes** asks exactly once more, without that button.
    - **Not this one** also silences the drift nudge for that block (`DriftPolicy.QuietBlock`, saved in `drift.json`):
      after an explicit decision, "you slid off it" would only shame. For the same reason it calls
      `POST …/tracker/desktop/skip-block` (not started → cancelled, the phone push's Skip), or the planner would announce the
      block as missed when it ends. It isn't retried: offline, the local half stands and the block stays open on the server.
    - A toast still out leaves when the block is started, worked on, or over (at its latest end, if extended), and when a
      minute inside the block no longer lists it (cancelled or moved, in the planner or by the phone's Not this one). Another
      block's toast replaces it.
  - **State.** Saved to `start-ramp.json` beside `drift.json`: settled blocks by id, kept a day past their end (an
    extended block keeps its id), a pending "In 2 minutes", and the blocks a block-end heads-up announced (below). A
    restart neither asks twice nor forgets the repeat.
- **The block-end heads-up** (`BlockEndPolicy`, `NudgeKind.BlockEnd`, on by default, `BlockEndEnabled`; prompt 24) is
  the ramp's mirror image: it helps with *stopping*, so a thought can be finished rather than cut.
  - **When.** 5 min before the end of a block from the heartbeat's `planned`, while someone is at the computer: "Thesis
    ends in 5 min" over "Next: Email at 11:30." / "Nothing planned after." The same `PlanView` as the ramp, trusted for 3
    minutes. `next` is named only when it starts at or after this block's end; one overlapping the block isn't what follows,
    so the toast says "Time to wrap up the thought." instead of guessing. Blocks under 20 min get none.
  - **Only a block the user is in**: `inProgress`, or a minute on plan while it covered within the last 10 min. A warning
    about a block they weren't doing would read as "you wasted it". Not held by a running timer — the block's own countdown
    rings only at the end.
  - **Which blocks.** `BlockEndBlocks`, its own Settings choice (same three as the ramp, All but Optional by default), so
    "Critical only" for the ramp doesn't silence these.
  - **Held** under the quiet conditions, with the minutes said as they are when it shows; let go under 1 min left.
  - **Once per block end**: settled by planner task id *with the end it was for*, so a block extended in the planner gets a
    new warning before its new end. The toast leaves at the end, and when an answer before the end lists the block with
    another end (extended, shortened) or no longer lists it (completed, cancelled, moved).
  - **The toast**: ordinary, `MuteAudio`, **OK** and **Note where I stopped** (prompt 27, below), `Expiration` at the block's
    end. No "10 more minutes": the server can't extend a block for a tracker token (its only extend is the planner push's +N
    min, after the end has passed), and the button isn't faked. A route for it would be a follow-up.
  - **The next block's ramp.** When the named next block starts within 10 min of the end, `NudgeService` tells the ramp
    (`StartRampPolicy.Announce`, saved in `start-ramp.json`): the ramp doesn't ask at that block's start, waits 3 min, and
    then follows its usual rules — settled without a word if the user moved on to it, the late toast if they haven't.
  - **Not in the gap between families**, like the chime: holding the ramp behind it would make the ramp late. It waits for
    an evaluation with no other toast and goes before the chime. State in `block-end.json` beside `drift.json`. Logs carry
    the block id and minutes only. The server's own "time's up" push (`PlannedBlockOverrun`, after the end, phone and web)
    is separate and stays.
