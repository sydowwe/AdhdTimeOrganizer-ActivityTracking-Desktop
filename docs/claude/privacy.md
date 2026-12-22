# Privacy before upload

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Privacy before upload
- Two layers. **At recording** (`PrivacyFilter`, poll loop): the user's `LocalRules` (stored under the old
  `IgnoreRules` key — old configs read unchanged) and private browser windows. Ignore beats hide-title. A
  hidden title becomes `"<product or process> - PRIVATE"` or the window is dropped
  (`PrivateWindowHandling`); process and product stay, so process-level server rules still map the time.
  The raw title goes no further than `ToSample`, so it never reaches the outbox. **At sending**
  (`TrackerRules`, send loop): the server's rules, as above.
- A local **process** pattern loses a trailing `.exe` (`PrivacyFilter.WithoutExeSuffix`), on save in the Privacy form and on
  load: process names are `Process.ProcessName`, so `chrome.exe` matched nothing (review L4). Exact, Contains and Wildcard
  only, and never down to bare wildcards (`*.exe` stays); a Regex is left as written.
- A local title rule matches the raw title **and** the normalized one: normalization strips the browser
  suffix, and with it a localized private-browsing marker.
- Private windows are recognised by title only: Firefox ends it with "Private Browsing", Edge writes
  "[InPrivate]". Chrome Incognito has no title marker and is not detected. A localized Firefox needs a
  hide-title rule on its own wording.
- `LocalRules` is **replaced, never mutated**: the poll loop iterates it on its own thread. That is also
  why edits apply from the next poll without a restart.
- **Lost rules hide more, never less.** When the rules can't be recovered (a damaged config and no usable `.bak`),
  `HideAllTitlesUntilReviewed` makes every window a hidden-title one — ignore rules still drop theirs — until the user saves
  the Privacy form, which says why at the top. It is saved (so a restart doesn't lift it) and written only while true. A rule
  with an unknown action becomes Ignore; one with an unknown match type loses that condition (process or title), so it
  matches more; one left naming nothing turns on `HideAllTitlesUntilReviewed`.
- A pause (`PausedUntilUtc`, `DateTime.MaxValue` = until resumed, and its start `PausedSinceUtc`) is saved, so a restart
  in the middle of one doesn't start recording early. The tray's timer resumes a timed one.
