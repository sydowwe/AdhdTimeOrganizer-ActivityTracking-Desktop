# The wire contract

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## The wire contract
- **A refused heartbeat is a lost minute.** The tracker cannot repair a batch the server calls
  malformed: a 4xx other than 401/403/408/409/425/429 is dropped (`ApiClient.Classify`). So every server
  bound is mirrored in `WindowLimits` and applied before queuing: a non-blank process name (the entry is dropped),
  ≤ 60 s active + background per entry,
  ≤ 60 s active per window, ≤ 200 entries, column widths, the 2000-byte (process, title) index limit, and
  ≤ 120 switches per entry (clamped, not refused).
  When the server's `DesktopActivityHeartbeatValidator` or `TrackingIngestLimits` change, change
  `WindowLimits` with them.
- **Every request names the build**: `X-Client-Version: desktop/<csproj Version>`, set once on the `HttpClient`
  (`AppVersion`). The server keeps the last one per tracker kind with "last seen" and calls a silent tracker "out of date"
  below its configured minimum. Keep the `desktop/` prefix and a plain SemVer after it — the server parses it.
- **A paused tracker still says it's alive** (servers from 2026-11-05). The server calls a tracker silent after 48 h
  without a report, and a pause reports nothing. So while paused and signed in, the send loop posts a heartbeat with
  `entries: []` at most every 6 h (`PauseKeepAlive`), the same as the phone's empty sync; a window stored in that time
  counts instead. It is not a minute: it skips the outbox, and its outcome reaches neither `LastSendResult`,
  `RejectedWindows` nor today's total. A server from before it answers 400, which waits the full 6 h and costs nothing.
  The newest outcome is shown only in "Copy diagnostics" (`PauseKeepAlive.LastAnswer`), so a "went silent while
  paused" report says whether the keep-alive went out and whether the server was too old for it.
- **Never send null or a blank title.** Missing product names and paths go out as `""`, and an untitled
  window takes its product or process name (`ActivityRecorder`). The current server accepts nulls, but
  servers from before 2026-10-18 answer a null with a 500 and a blank title with a 400, and a user's
  tracker may meet either server.
- **`backgroundSoundSeconds` is measured, not flagged** (servers from 2026-11-24, server desktop prompt 13): the part of an
  entry's background seconds during which its process was playing sound (`ActivityRecorder` sums the spans whose background
  observation played; `WindowLimits` keeps it within the background seconds; `OutboxStore` merges it by summing). A server rule
  set to "count while playing sound" credits exactly these seconds to its activity in History — `isPlayingSound` can't stand
  in, it is any moment of the minute. Whether background time counts at all is the server rule's setting, never decided here.
  An older server ignores the field; an outbox file from before it reads as 0. Pinned as `heartbeatEntry` in
  `DesktopTrackerWire.samples.json` (`WireSampleTests.TheHeartbeatEntry_IsWrittenAsTheSample`).
- **Process names must stay identical to `Process.ProcessName`** (file name minus a trailing `.exe`).
  Users' mapping rules on the server match on them. Changing a process name or the title
  normalization changes which rules match and splits the distinct-entries grid. Do it deliberately and
  say so.
- **Rule matching: the server is authoritative; `Services/Matching/` is its one sanctioned port.** The
  tracker downloads the user's active rules (`GET /api/tracker/desktop/rules`, ETag → 304,
  at most every 5 min, memory only, forgotten on sign-out) and, just before sending a window, drops the
  entries whose winning rule ignores — so an ignored title never leaves the machine. It needs *every*
  rule, not only the ignore ones: first match wins after the specificity sort, so a narrower activity rule
  shadows a broad ignore rule. The heartbeat still applies the same rules (stale cache, old trackers).
  - **Must answer exactly what the server answers.** `Tests/DesktopMappingRuleSet.vectors.json` is a copy
    of the server's `AdhdTimeOrganizer.Tracking/domain/helper/mapping/DesktopMappingRuleSet.vectors.json`;
    both test suites resolve it and each fails when the other repo's copy differs. Matching changes start
    on the server: change it, its vectors, copy the file here, port. Never edit only this copy.
  - Resolve on what the heartbeat resolves on: a missing product or blank title is `""`, not null.
  - If nothing is known yet and the download fails, the send pass **waits** rather than upload unfiltered.
    A 404 (server older than the route) counts as "no rules": it filters on arrival, and waiting would
    hold the outbox forever.
  - The port only decides drop / keep. Which *activity* a window maps to comes from the server — see the
    next point. Never derive it from the port.
- **The heartbeat answers with what the minute resolved to** (servers from 2026-10-18; `Models/ServerResolution.cs`):
  the minute's active seconds by target, each with the server's `onPlan` verdict, and the planner blocks covering
  it (with `inProgress`, and since 2026-12-26 `isFixed`: a booked appointment); from 2026-10-19 also the next block today (`next`) and whether a timer runs (`timerRunning`).
  The tray's "now", the drift nudge and the start ramp read it, and nothing else may decide any of them. An older server answers a bare
  count: `ApiClient.ReadHeartbeatResponse` reads that (or anything unreadable) as "no answer" — the window is still
  sent, only the glance and the nudge go without. `target` stays a string so a target the server adds later can't fail
  the parse. `GET …/coverage` (404 = older server: no prompt) is fetched hourly, only while drift nudges are on.
  - **Both answers are pinned by `Tests/DesktopTrackerWire.samples.json`**, a copy of the server's
    `AdhdTimeOrganizer.Tracking/application/dto/response/desktop/DesktopTrackerWire.samples.json`, the same arrangement as
    the matcher vectors: the server checks it against its DTOs and live routes, `WireSampleTests` read it through
    these models, and each side fails when the other's copy differs. A wire change starts on the server.

- **Browser sign-in is the RFC 8252 loopback flow** (servers from 2026-10-19). The tracker listens on
  `http://127.0.0.1:<free port>/cb` and opens `<WebAppUrl>/connect/tracker?redirect_uri=…&code_challenge=…&state=…`.
  The user confirms there, the browser comes back with `?code=…&state=…`, and `POST /api/auth/tracker/token`
  `{ code, codeVerifier, redirectUri }` answers with the same token pair as `/auth/tracker/login`. The server
  accepts exactly that redirect shape: the IPv4 literal (never `localhost`), any port from 1024 up, path `/cb`,
  nothing after it. The challenge is S256 only, the state is 16–128 base64url characters, and a code lives a minute
  and is spent by its first exchange, even a failed one. Change `BrowserSignIn` and the server's `TrackerSignInRules`
  together. A 404 from the exchange means an older server: the password form still works there. A stray request — a
  favicon, a wrong state, a connection reset before its request arrived — is not ours and the wait goes on; only the
  listener's own socket failing ends the sign-in, with its own message (`BrowserSignIn.DescribeFailure`).
- **Tracking starts on `ApiClient.SignedIn`, not on the sign-in form's answer** (review L13). A password login or a code
  exchange takes no cancellation, so one still in flight when the form is closed may save a session afterwards; the event
  (raised by every sign-in that saves one, never by a refresh) is what the tray starts tracking on, posted to the UI thread.
