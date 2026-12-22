# Forms

Moved out of `CLAUDE.md`, whose index says which file holds a section named here in quotes or italics.

## Forms
- **One display name, `AppName`.** `Full` ("AdhdTimeOrganizer Activity Tracker") where Windows lists apps side by side:
  the exe's `AssemblyTitle` / `Product` (Task Manager, Startup apps), the toast registration (`NudgeNotifier`), the
  installer (`--packTitle`). `Short` ("Activity Tracker") where the context already says which app: the tray, window
  titles, toast and balloon titles. Only names people see — never rename the exe, assembly, package id, `Run` entry, mutex
  or data folders for it (see "What the installer must not break").
- **Laid out by panels, never by pixel positions** (`TableLayoutPanel` / `FlowLayoutPanel`, auto-sized): under
  `PerMonitorV2` the font scales and a hand-placed control does not. The few fixed widths left scale with the font.
- **Every field has a name a screen reader can say.** Settings rows go through `AddRow`, which names the field after its
  label (a checkbox reading "On" is read as "Drift nudges") and makes the hint its `AccessibleDescription`; a label sits
  just before its field so its mnemonic moves there. Mnemonics are unique per tab and never `S` (Save).
  `FormAccessibilityTests` / `LoginFormTests` fail on a nameless field or a repeated mnemonic. An error line that changes
  under the user is said with `FormAccessibility.Announce` — a screen reader never reads a label that merely changed.
- **Colours come from the system.** No `Color.Red` / `Color.Gray`: hints are `SystemColors.GrayText`, errors
  `FormAccessibility.ErrorColor`.
- **Dark mode follows Windows**, read once at start (`Application.SetColorMode(SystemColorMode.System)` in `Program.cs`);
  a change shows from the next start. Windows still draws some controls light (seen on .NET 10.0.103): a tab control
  (use `ThemedTabControl`, which paints itself in dark mode), a `DropDownList` combo, a tab page's visual-style body and a
  `DataGridView`'s headers, gridlines and scroll bars (`FormAccessibility.FollowColorMode`; the scroll bars take
  `DarkMode_Explorer` through `Win32.UseDarkExplorerTheme`). High contrast is always left to Windows.
- **One tray dialog at a time** (`OpenDialog`, review L12). Sign-in, Settings and Privacy are modal, but the tray's menu is
  not a window a modal dialog disables: a second Settings opened over the first (each saves all its values, so OK on the
  older one would undo the newer one's change), a second sign-in form started a second browser sign-in, and Exit closed the app
  under an open one. While one is open (owner's rule, 2026-11-24): asking for **the same** one — from the menu, a
  double-click or a toast's Sign in — brings it, or the dialog it opened (Settings' Privacy), to the front; asking for
  **another**, or Sign out, Exit or Restart to update, closes the open one as cancelled (unsaved changes go) and does what
  was asked once its `ShowDialog` has returned, posted to the UI thread — never inside the closing dialog's modal loop. A
  new tray dialog gets a `TrayDialog` kind and goes through `DeferToOpenDialog` and `_dialog.Show`, never a bare
  `ShowDialog`.
- **Forms can't be unit-tested for looks**: the owner checks each changed form at 100 % and 150 % and in dark mode before
  it is committed.
