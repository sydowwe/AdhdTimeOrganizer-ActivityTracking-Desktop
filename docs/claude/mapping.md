# The evening review and "This is…"

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## The evening review of unmapped time
- **Why:** drift, the tray's "now" and History read the server's mapping, and time no rule maps is invisible to all of
  them. Once, at the user's evening, one toast: how much of today on this PC is unmapped and the top two apps, with
  **Review** (opens the web app's evening review page, `/activity-tracking/desktop/review?date=<the evening's day>`:
  one card per unmapped app, busiest first, answered Map / Ignore / Skip; the rule grid is its "Edit rules" link — the
  page since 2026-11-10, the distinct-entries grid before) and **Not
  today**. `NudgeKind.UnmappedReview` shares the toast plumbing but is not a nudge: no quiet conditions (Windows holds
  toasts itself), its own Settings switch (`UnmappedReviewEnabled`, on by default), independent of drift nudges.
- **The tracker decides nothing about mapping.** The evening moment is the server's (`GET /api/tracker/evening-shutdown-moment`,
  the same instant the phone uses and the evening-shutdown push sweeps with); what is unmapped, which apps are worth
  naming and whether to ask at all is `GET …/desktop/unmapped`'s, and **an empty `apps` list is the server's "don't
  ask"** — no threshold is repeated here. The review itself is the web app's; the tracker's token writes no rule but the two
  shapes of "This is…" (below), and a browser (`isBrowser`) is mapped by title, never by process, in both.
- **One look per evening.** `UnmappedReviewStore` keeps the last handled moment, marked whether the evening ended in an
  invite or in nothing to say, so neither a restart nor a second pass asks again. A moment more than 3 h old
  (`UnmappedReviewPolicy.Window`) is missed, not late. **The server names the evening just gone beside the next**
  (`previousMomentUtc`): once a moment passes it answers tomorrow's as the next, so without it a PC that slept through
  22:00 — or only refreshed after it — lost tonight's invite. `UnmappedReviewPolicy.Pick` takes the previous one while it
  is due, else the next. **Each evening carries its own day** (`date`): bed at 01:30 sends at 00:30 the next date, so
  `unmapped?date=` and Review's `?date=` name the day that is ending. A server from before these fields sends neither,
  and the tracker behaves as it did. Stays quiet while tracking is paused, while nudges are quiet by choice (held, see
  "Quiet nudges for…") and while signed out; a server
  from before the routes ends it for the session; a failed read is retried in 5 min, not every pass.
- The toast names **apps** (product or process name), never a window title, and the log carries counts only.
- Both answers are pinned by `DesktopTrackerWire.samples.json` (`unmapped`, `eveningMoment`) like the others. The tray's
  "Map apps for drift nudges…" stays: it is the week's view, tied to drift nudges, and opens the distinct-entries grid.

## This is… (map the window in front)
- **Why** (prompt 29, ideas B3): drift, the chime, the tray's "now" and History read the server's mapping, and unmapped time is
  invisible to all of them until the evening review, when "Google Chrome, 1 h 10" has to be reconstructed. In the moment the user
  knows what it is.
- **Where.** The tray's **This is…**, under the status line, about the window the menu was opened over (the newest real window of
  another process, `CaptureFocus.PickReturnTarget`, as for the capture box), and an optional global hotkey
  (`AppConfig.MapWindowHotkey`, **empty by default**, Settings' "This is… hotkey", a second `GlobalHotkey`; the same chord as the
  capture hotkey is refused) about the window in front. Signed out it says so and does nothing.
- **The server decides what the window maps to** (decided 2026-12-01). `ActivityTrackerService.DescribeForMapping` builds the window
  as it would be uploaded — normalized, through the local privacy rules (a `PrivacyFilter` of its own: the poll loop's is not
  thread-safe), an untitled window under its app's name — and `POST /api/tracker/desktop/window` answers `{ target, mappedTo,
  isBrowser, siteName }` from the server's matcher. The port never says what a window maps to; the heartbeat's `resolution` is
  per minute, not per window. Asked each time the menu opens (the item says "This is…" until the answer turns it into "This is…
  (Chrome)", "Word → Thesis" greyed, or hides it; an answer from an earlier opening is dropped) and again when the picker opens.
- **What is offered** (`MapWindow.Decide`): an app → its exact process; a browser → **every page of the site** (`Contains` on the
  server's `siteName`, the default) or **only this page** (`Exact` on the title), never the process. Nothing for a window a local
  rule keeps off the record (not even asked about), a server ignore rule, one already mapped (says to what), a browser whose title
  a local rule hides (no process rule for a browser, and the hidden title names no page), or a server without the route (404 →
  the item hides). A hidden title on an app still offers its process. **No Ignore** here (a privacy act: the Privacy form or the
  web) and **no backfill**: a rule maps from now on, like the review page (both decided 2026-12-01).
- **The picker** (`MapWindowForm`): a tool window like the capture box, one at a time, Enter maps, Esc cancels, the keyboard goes
  back to the window. The list is `GET …/desktop/activities`, the likely ones first (`MapWindow.Suggested`: the planned block
  covering now, today's busiest activities here, the away answers), searchable by every word, case and accents aside. The write is
  `POST /api/tracker/desktop/rules` (`MapWindowRequest`: `processName`, `windowTitle`, `titleMatch`, `activityId`); `MapWindow.Classify`:
  409 a rule with that pattern exists (maybe switched off), 404 the activity is gone, 400 a shape the server refuses, anything else
  "nothing was saved, try again". Nothing is queued or retried: the user is looking at it.
- **After a write** the tray's balloon says "Chrome · Gmail → Thesis" and `RefreshRulesNow` marks the rules stale
  (`TrackerRules.MarkStale`), so the before-upload filter downloads them for the very next window it sends instead of within 5 min.
- **Pinned** as `windowRequest`, `window`, `mapWindowRequest`, `windowMapped` in `DesktopTrackerWire.samples.json`. Logs carry the
  status, the rule id and the shape (`Contains` / `Exact` / process), never a title, an app or an activity's name.
