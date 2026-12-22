# Releasing

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Releasing

The tracker is distributed with **Velopack**: a `Setup.exe` that installs per user without admin rights, and quiet
updates from this repo's **GitHub Releases** (public, so no token ships in the app).

**Cutting a release.**
1. Deploy the server first if the release relies on a server change (as with the refresh recovery above).
2. `./scripts/release-tag.ps1 -Bump patch` (or `minor` / `major`, or `-Version x.y.z`; `-DryRun` only checks). On a clean
   `main` it runs the full test suite, raises `<Version>` in the app's csproj, commits `release: <version>` and makes the
   annotated tag `v<version>`. It refuses anything but plain `x.y.z` higher than the current version (Velopack only offers a
   higher one; the server parses the header) and a tag that already exists here or on origin. It pushes nothing.
3. `git push origin main`, then `git push origin v<version>`. The tag push runs `.github/workflows/release.yml`: first the
   CI job (`ci.yml`: every test but the `NativeSmokeTests` cases that need a signed-in desktop, `-NotTrait 'Needs=Desktop'`,
   and the Release build), then, only if it passes, `scripts/release.ps1 -Upload` in a job of its own — the only one
   holding `contents: write` — with the workflow's own `GITHUB_TOKEN`, which refuses a tag that disagrees with the csproj.
   The GitHub release's text is the commit subjects since the previous `v*` tag (the `release:` commit left out).
4. Installed trackers find it within 6 h (`UpdatePolicy.CheckEvery`), or 2 min after their next start, download it quietly,
   and show "Restart to update" in the tray; otherwise it applies at the next start.
5. To make the server's tracker-silence notification say "out of date" for older builds, set the server's
   `TRACKER_MINIMUM_CLIENT_VERSION_DESKTOP` env var (`TrackerMinimumClientVersion:Desktop`). It is advisory only: nothing
   is refused. Not on every release — give installed trackers a few days to pick the new one up first.

**Trying the pipeline without publishing:** Actions → Release → Run workflow (on `main`). It runs the same tests and pack,
uploads nothing (`release.ps1` refuses `-Upload` off a tag in CI), and keeps the packages as the `release-dry-run` artifact
for 3 days. The button appears once the workflow with `workflow_dispatch` is on GitHub's `main`.

**Every push to `main` and every pull request** runs `ci.yml` alone: the same tests and Release build, read-only, nothing
packed. A red run there is a release that would not go out. **A warning fails CI** (`TreatWarningsAsErrors`, set in the
CI job only, so a local build just shows it); NuGet's vulnerability-audit warnings NU1901–NU1904 are the exception, so a
fresh advisory doesn't block a release that has no fix to ship.

**The same tag builds the same dependencies.** Package versions are exact (no `4.*`), and each project has a
`packages.lock.json` pinning every package, transitive ones included, by version and content hash
(`RestorePackagesWithLockFile` in `Directory.Build.props`). CI restores in locked mode (`RestoreLockedMode` when
`CI=true`, plus an explicit `dotnet restore --locked-mode` step), so a lock file that disagrees with the project files fails
the run instead of being quietly rewritten. Locally a restore after a package change rewrites the lock file: commit it with
the change and read its diff. The lock files cover `win-x64` only.

Locally: `dotnet tool restore` (vpk, pinned to the Velopack package's version in `.config/dotnet-tools.json`), then
`./scripts/release.ps1`. Output goes to `artifacts-release/` (gitignored). **Never commit a signing certificate, its password
or a release token.** Releases are unsigned today: SmartScreen warns once, on the downloaded `Setup.exe` ("More info → Run
anyway"). Updates are fetched by Velopack's updater, not a browser, so they carry no Mark of the Web and don't warn.

**What an installed tracker trusts.** Unsigned, it applies whatever this repo's releases offer, so the trust chain is the
GitHub account, the `v*` tags and the release workflow. Each link is held: the packages are locked (above); the actions
are pinned to commit SHAs, the release in a comment beside each (a tag can be moved to other code, a commit cannot —
update both workflow files together from `git ls-remote --tags`); only the pack job can write; and `v*` tags are meant to
be protected by a tag ruleset (Settings → Rules → Rulesets: create, update and delete restricted, repository admins
bypass), a repo setting only the owner can change. Signing stays off by decision (2026-11-23): one user, and updates
don't warn.

**What the installer must not break** — each of these fails without an error:
- **The install folder is not the data folder.** The package id is `AdhdTimeOrganizer.Tracker`, so it installs to
  `%LocalAppData%\AdhdTimeOrganizer.Tracker\` (`current\` holds the app, `Update.exe` beside it). An uninstall deletes that
  folder whole. Config, outbox and state stay in `%LocalAppData%\AdhdTimeOrganizer.ActivityTracking.Desktop\` and the logs in
  `%LocalAppData%\AdhdTimeOrganizer\logs`, so an uninstall keeps unsent minutes and a reinstall resumes. Never give the
  package either of those names.
- **The `Run` entry follows the exe.** `current\AdhdTimeOrganizer.exe` keeps its path across updates, so updates never touch
  the entry. Its command carries `--minimized`, as does "Restart to update": those starts are silent, and any start without
  it (Start menu, the exe, the installer's first run) shows a "running" balloon once recording
  (`TrayApplicationContext.StartedByUser`). `AutoStartHelper` compares the whole command, so changing it rewrites every entry. The installed build takes the entry over from a build run from source at start (`AutoStartHelper.Reconcile`).
  A build from source never moves an entry whose exe exists. The uninstall hook removes the entry if it starts the
  installed exe (`RemoveIfOwn`).
- **An update goes through the normal exit.** "Restart to update" in the tray calls `WaitExitThenApplyUpdates` — the
  updater waits for this process — and then the ordinary exit: flush, toasts removed, notifications unregistered, mutex
  released. Never use `ApplyUpdatesAndRestart`: it ends the process itself and skips all of that.
- **Only the first instance applies an update at start.** Velopack's apply-on-start is off (`SetAutoApplyOnStartup(false)`
  in `Program.cs`): it runs inside `VelopackApp.Run()`, before the single-instance mutex, and the updater stops every
  process in the install folder — so a second launch (Start menu clicked while the tray runs) would end the running tracker
  without its exit. `UpdateService.ApplyPendingAtStart` applies a downloaded release after the mutex, in the first
  instance only and before anything starts (`UpdatePolicy.ApplyAtStart`); a second launch just says "already running".
- **Never apply at a start the updater made.** After a *failed* apply with `restart: true` the updater starts the old build
  again (Velopack 1.2.161's `apply.rs`; its docs: "restarts the application after updates are applied (or if they
  failed)"), and that build finds the same release waiting — applying it would loop. Velopack's own apply-on-start skips
  when `VELOPACK_RESTART` is set; ours skips when `UpdateService.StartedByUpdater`, set by the `OnRestarted` hook in
  `Program.cs`. Don't read `VELOPACK_RESTART` yourself: `VelopackApp.Run()` clears it before anything after it runs. The
  release waits for the next ordinary start or "Restart to update". Recheck this when upgrading Velopack.
- **The published folder must hold the Windows App SDK runtime, the extracted Insights dll and the icon file.**
  `release.ps1` checks them after `dotnet publish` (self-contained: .NET and the Windows App SDK both travel with the app,
  about 165 MB before compression). `NativeSmokeTests` checks the same dll in a build.
- **Uninstall while the tracker runs** may end it without a flush (Velopack stops processes in the install folder). The
  minute in progress is lost, nothing queued is.

**Updates are one-way.** The first run of a newer build may migrate what it saved (the plain-text refresh token became
DPAPI-protected that way), and an older build can't read the migrated form: going back means signing in again. Velopack
doesn't offer a lower version anyway; to roll back, release a higher version with the old code.

A build run from `bin/` or `artifacts-cli/` is not installed: it never checks for updates, and its tray line says
"built from source, no updates".
