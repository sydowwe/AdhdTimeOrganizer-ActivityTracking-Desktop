# Durability, threads and the session

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Durability and threads
- Every finished window goes to the **outbox on disk** before anything tries to send it. Exit, suspend,
  logoff, session end and **pause** call `ActivityTrackerService.Flush()` (pause after giving the poll loop up to 1 s to
  finish its poll). Restarting the poll loop for a new poll interval (`Stop`, then `Start`) does not flush: recording
  carries on. Don't add an in-memory-only queue.
- **Every state file goes through `JsonFile`** — config, outbox, captures, `today.json`, the nudges' and the evening
  review's state. `Write` writes `.tmp`, **flushes it to the disk**, then moves it over: without the flush a power cut can
  leave a zero-length file. Don't hand-write "temp, then move" again. `TryRead` tells **Missing**, **Unreadable** (empty,
  cut short, not JSON, `null`) and **CouldNotOpen** (locked, denied) apart: only an unreadable file may be set aside; one
  that could not be opened is left for the next try.
- **The outbox keeps what it can't read.** `OutboxStore.Pending` renames a file that isn't a window to `.json.bad` (logged
  once, by the rename; out of every pass and the count) and deletes `.bad` files once they are older than the outbox
  retention, by last write. A file it can't open is skipped and logged once, and goes on a later pass. `Save` sets a
  damaged copy of the same minute aside before writing, and never writes over one it can't open: it throws, and the poll
  loop logs the minute as lost.
- **Snapshots taken under a lock and written outside it carry their order.** `NudgeService.Evaluate` numbers each
  evaluation's drift / ramp / chime snapshots under `_lock`, and `OrderedStateFiles` drops one older than what its file
  already holds — a poll and a button press could otherwise write the older state last.
- **`config.json` never falls back to defaults silently** (`AppConfig.Load(path)` → `ConfigLoad`): the tray's first act
  without a session is a save, which used to overwrite a damaged file — rules, pause, chime choices and all. A file that
  loads is copied to `config.json.bak`, and every save writes it too — a backup only from the start would be a session
  behind, and a hide-title rule added since would be missing from the restored copy. A damaged one goes to `config.json.bad` (one kept), then `.bak` is used, **without its
  refresh token** — it has been rotated since, and the server answers a rotated token by revoking every session of the
  account — then defaults with `HideAllTitlesUntilReviewed` (see "Privacy before upload"); either is saved at once. One that
  can't be opened (after ~2 s of retries) gets the same fall-back but is neither moved nor saved over — not by the load, and
  not later in the run: that stand-in's `Save` does nothing, because the tray saves at once when there is no session and the
  stand-in never has one. The next start reads the real file; changes made meanwhile are lost, and the notice says so. The
  tray says what happened once, in a balloon, in counts (`ConfigLoad.Notice`).
- **A config value this build doesn't know costs that value, not the file.** Config enums use `LenientEnumConverter`
  (writes the member name like `JsonStringEnumConverter`; an unknown name reads as an undefined value), and
  `AppConfig.Normalize` resets those, `null` lists and blank URLs to their defaults and clamps each number to its
  `ConfigLimits` range — the same ranges the Settings form offers. A new config enum or number gets both. The file format
  stays what 1.2.1 reads: a new field is written only when it differs from its default (`WhenWritingDefault`), unless an
  older build ignoring it is harmless.
- The send loop runs for the app's lifetime, independent of pausing. The poll loop stops when tracking is paused.
- **One bad window must not block the outbox** (review M3, `SendRetryPolicy`). Windows go oldest first. No answer
  (offline, timeout, DNS), signed out, rules not known yet, a 401 the refresh couldn't cure, 403, 408, 409, 425 and 429
  end the pass at once: the rest would wait the same way. A **5xx** is the window's own failure: the pass tries the
  newest window next (the probe) — stored, the server works and the pass walks on past the failing one; failing too,
  it ends. Three failures in a row end it as well. A window that failed 3 times **with another window stored between
  each failure** is held back — skipped for 2 min, doubling to an hour, then tried again. Never dropped: it stays in the
  outbox and under the 30-day retention, and is left out of the stall notice's "oldest" (the others are arriving), not
  out of the count. Only a stored *window* is evidence: a heartbeat route failing while the rules download works holds
  nothing back. A 403 is never stepped over (the account lacks the permission, for every window). The counts are in
  memory; a restart costs three failures. Order doesn't matter downstream: drift, ramp, block-end and chime skip a
  minute older than one already seen (and any older than `FreshFor`), the tray's "now" keeps the newest, and today's
  total settles per window.
- **The loop backs off when nothing gets through**: 10 s, doubling to 5 min; back to 10 s on the first window stored or
  refused, on an empty pass, and on `RequestSend()`. A new minute closing wakes the loop only while it isn't backing off
  — it used to wake it every minute, which would undo the backoff. A `Retry-After` (429, 503) holds the outbox for as
  long as it says, up to an hour, and a `RequestSend()` doesn't cut it short.
- **Lost minutes are counted, both kinds**: refused by the server (`RejectedWindows`) and deleted unsent past the 30-day
  retention (`OutboxStore.ExpiredWindows`, once a log line only). The tray's "dropped", the upload notice's batch and
  "Copy diagnostics" count both; the notice says which it was.
- **Today's total (`TodayTotal`) counts a window when it is queued**, so unsent time is in it, and takes back
  what never got stored (entries a server rule drops, a window the server refuses) only once the outbox reports the window settled (`OutboxStore.Remove` returns true): a
  window rewritten in flight goes again as a whole, and subtracting on both sends would count its drops twice.
- **Never touch WinForms objects from the poll or send loop.** The tray pulls `GetStatus()` on a UI
  timer. A status event that set `NotifyIcon.Text` from the poll thread once threw out of the loop's own
  catch and silently ended tracking. (`NotifyIcon.Text` also throws past 127 characters, so it's
  truncated.)
- A session ends only when the server refuses the refresh token (400/401/403). Being offline, a throttle,
  a 409 or a 5xx keeps it. While signed out, tracking continues into the outbox. **At start, with a saved token, recording
  starts at once and the session is restored in the background** (`SessionStartup`, review L8): recording needs no network,
  and a restore on a network that swallows the request takes the 30 s HTTP timeout. The sign-in form comes only after the
  restore says there is no session. The decisions are the
  **pure** `Services/RefreshPolicy.cs`; `ApiClient` only sends and keeps the clock.
- **Signing out revokes the token on the server, best-effort** (review M5). `ApiClient.SignOut` clears the session at once
  and then, in the background, posts the refresh token to `POST /api/auth/tracker/logout` with the access token held. A 401
  (the access token expired through a pause) or no access token yet gets one refresh — that pair is used for the revoke
  only, never saved — and one more logout. 10 s for all of it, no retry; a 404 is a server from before the route. A changed
  server URL in Settings revokes against the old URL. When the server itself refused the token nothing is sent
  (`EndSession`). The tray never waits for it.
- **The access token is refreshed a minute before it runs out** (`RefreshPolicy.RefreshAhead`), inside the same gate and
  rules — every expiry used to cost a 401 first (80 in three days). The lifetime is `exp` − `iat` from the token's
  payload, read without a signature check and measured from its arrival on this PC's wall clock, so a PC clock minutes
  off the server's doesn't refresh on every request, and a sleep past the expiry refreshes before the first request. An
  unreadable token, or one living under 2 min, is refreshed on a 401 as before; a refresh ahead that fails sends with the
  token held. Nothing else in the payload is read: it holds the account's email.
- **A refresh whose answer may have been lost is not sent again for 6 s** (`RefreshPolicy.ReplayDelay`). That
  covers a refresh that failed after it was sent, a timeout, a 409, a 5xx or a 2xx without both tokens; a
  request that never left (DNS, connect, TLS) can go again at once. The server rotates on every refresh. For a
  token client it exchanges a replay of the rotated token again when the successor was never used and the
  latest rotation is 5 s – 72 h old (`RefreshTokenService`, lost-response recovery). Inside the 5 s it answers
  409, "rotated moments ago" — a server from before 409 answers 401 there, which ends the session — and any
  caller (send loop, rules, coverage) could be the one replaying. While held back, a refresh reports
  `Unavailable` without sending. A rotated pair is saved (`config.Save()`) before it is used.
- **Exit doesn't abandon a refresh on the wire.** Once sent, it may finish for `ApiClient.ExitGrace` (3 s) after
  its caller is cancelled, and `ActivityTrackerService.Dispose` waits longer than that for the send loop.
  Abandoning it throws away the pair the server already rotated to.
- **Deploy the server before a client build that relies on the recovery.** A server without it revokes every
  session of the account on a replay of a rotated token, so against one a lost answer still signs everything out.
