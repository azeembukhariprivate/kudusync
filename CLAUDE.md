# KUDUSYNC

Keep folders in step: backups, mirrors and two-way sync, with schedules, a tray part and a SyncToy import.
Part of the KUDU family of free, open-source (MIT) Windows apps by Azeem Bukhari.

## Working with Azeem (the owner)

- **Branches:** work on `main` and push to `main`. Ask before creating any other branch.
- **New features:** first say what you understood, and ask your doubts and suggestions, one question at a time.
  Only start building when Azeem says "build".
- **Look:** keep the app's current look. No redesigns unless asked.
- **About window credit:** "Made by Azeem, with Claude and ♥" (the heart in the accent colour). Keep it.
- **Commits:** author `Azeem Bukhari <12558389+azeembukhariprivate@users.noreply.github.com>`. Clear messages that say
  what changed and why. Don't put AI model names or versions in commits, code or docs.
- **Words:** the app's text, README and release notes use plain everyday words, not technical jargon.
- **Before pushing:** build and run the tests locally, and re-read the diff. After pushing, watch the GitHub Actions
  build until it's green; fix failures, never skip or disable a test to get green.

## How the app is built

- .NET Framework 4.8 WPF app. The screens are built in C# (no XAML compiler); the themes (`Themes/Light.xaml`,
  `Dark.xaml`, `Styles.xaml`) are XAML loaded at startup as embedded resources, using resource keys such as `Accent`,
  `Text`, `SurfaceBg`. Use the helpers in `Controls/Ui.cs` and existing keys rather than hard-coded colours.
- It builds with the plain .NET SDK on any OS (Microsoft.NETFramework.ReferenceAssemblies); it runs on Windows 10/11.
- Logic that doesn't need Windows lives in `Core/` and is tested by `tests/KUDUSYNC.Tests` (a .NET 8 console program).
- `KUDUSYNC.exe --self-test` drives the real app on Windows (GitHub Actions runs it, keeping screenshots of every window as
  a build download). Add a self-test step for new screens and features.
- Settings live in `HKEY_CURRENT_USER\Software\KUDUSYNC`; a portable copy (1.9: `KUDUSYNC.portable` next to the exe, put
  in the portable zip by the workflow) keeps them in `Data\settings.txt` and its files in `Data\` (shared
  `Core/Portable.cs`: `SettingsStore`, `Portable.Place`; its first start brings this PC's settings and files, leaving
  out `AppInfo.PortableLeaveOut`: nothing). The Inno Setup installer (`installer/KUDUSYNC.iss`) installs per user,
  without administrator rights.

```
dotnet run --project tests/KUDUSYNC.Tests -c Release
dotnet build src/KUDUSYNC/KUDUSYNC.csproj -c Release -o out/KUDUSYNC
out\KUDUSYNC\KUDUSYNC.exe --self-test        (Windows only; needs administrator rights)
```

## Notes

- Earlier versions (1.2): `Core/Versions.cs` reads a side's history folder ("_KUDUSYNC History\<run time>\<path>") into
  versions per file; `AsItWas` picks, for each file, the earliest version kept at or after a run (else the file now);
  `CopyAsItWas` writes that into a new, empty folder outside the backup (`CheckTarget`); `PutBack` keeps the current file
  first (`History` with `always`, even for pairs that keep nothing). The window is `Views/VersionsWindow.cs`.

- Restore everything (1.6): `Core/Restore.cs` (`Backups`: one-way pairs; `CheckTarget`: outside the backup and its kept
  versions, files in it allowed; `Plan`: the backup now, or `Versions.AsItWas` before a run, each file Copy / Same (size and
  time within 2 s) / PutAside; `Run`: the file there moved into "_KUDUSYNC Put aside\<run time>\" first, the copy written
  as ".kudusync-tmp" then put in place, put back if the copy fails). `Views/RestoreWindow.cs`: four steps (which, when,
  where, check); opened from the header and the welcome page (`MainWindow.ShowRestore`), not while a sync runs.

- Backups that need looking at (1.4): `Core/Alerts.cs` finds them from the pairs and the run history (`Find`): the
  last run was a scheduled one that failed or was paused (red) or ran with problems (orange); or the pair hasn't really
  backed up (Ok or Warnings) since two scheduled times went by (`MissedSince`, with 30 minutes' grace; from when the
  schedule was first seen, `AlertState.Watched`). `alerts.json` keeps what was looked at (`Seen`) and notified
  (`Notified`). `Views/Toasts.cs` shows Windows notifications that stay in the notification centre (its name and a
  "kudusync:" link registered for the current user; the short notification when Windows can't); the scheduled run, the
  tray (every 5 minutes: icon with a red/orange dot) and the main window's banner (`ShowAlerts`) use them.

- NAS and network shares (1.7): `Core/Reconnect.cs`. `Reconnect.IsConnectionLost` (Windows' network error numbers in an
  IOException); `Executor.WaitForNetwork` (set by `SyncSession.Execute` when a side is a network folder): on a lost
  connection it waits (`PatientWaits`, about two minutes), connects again and does the file again once; if it doesn't
  come back, `LostConnection` is set, the rest is marked failed without trying, the run is Failed with `WaitingFor`.
  Scheduled runs wait `PatientWaits` for a share at the start (`QuickWaits` otherwise). `WakeOnLan`: the server's hardware
  address is noted while it's reachable (local addresses only, SendARP, `network-drives.txt` in the data folder) and the
  magic packet is broadcast when a run can't reach it. `RunResult.WaitingFor` + `Reconnect.Waiting`: the tray's 5-minute
  check (`Tray.CatchUp`) runs a scheduled backup that couldn't reach its share once it's reachable (trigger
  `Triggers.NetworkBack`, once). `MappedDrives.ToNetworkPath`: a letter for a network folder becomes its `\\server\share`
  path in `Locations.FromPath`, and for older pairs in `Locations.Resolve`. Tests use `Executor.FaultForTests` and
  `SyncSession.WaitForNetworkForTests`; the self-test takes its share away mid-sync with `net share /delete`.

- Other languages (1.3): the shared `Lang`/`LangUi` (kudu-common) put each window into the chosen language as it's shown.
  Texts made in code for lists, the tray menu and its balloons, notifications, schedules and the run summary call
  `Lang.T` (`Model.cs`, `RunLog.cs`, `Locations.cs`, `Tray.cs`, `Notifier.cs`); the log files' own labels stay in English. Texts are in
  `src/KUDUSYNC/Lang/<code>.txt`, made and checked with kudu-common's `tools/lang.py`; when adding or changing a text,
  add it to every language file (`tools/lang.py check ../kudusync`).

- Command line for scripts (1.8): `Core/Commands.cs` (`--list`; `--sync <pair>...` or `--all` (the pairs `InRunAll`),
  by name in any case or id (`Find`: a name two pairs share is refused), each through `Runner.RunUnattended` with
  `Triggers.CommandLine`, so the safety pause and history work as for scheduled runs; `--preview` plans only; exit 0
  all synced, 1 problems/conflicts/paused/skipped, 2 wrong command line, 3 failed) on the shared
  `ScriptArgs`/`ScriptOutput` (kudu-common's `Core/Scripting.cs`). `Program.Main` runs it after `--data`, before
  anything else. `cli/` is kudu-common's console helper, built in the workflow as `KUDUSYNC.com`; the self-test syncs
  through it (`ScriptRound`) and the workflow tries it from PowerShell and a batch file. Output stays in English.

## Shared code (kudu-common)

The files listed in `.kudu-common` (the look and controls in `Controls/`, `Core/Admin.cs`, `AppInfo.cs`, `Args.cs`,
`ThemeManager.cs`, `Unelevated.cs`, `UpdateChecker.cs`, `Views/Dialogs.cs`, `Views/Screenshots.cs`, ...) are copied from
[kudu-common](https://github.com/azeembukhariprivate/kudu-common) and start with a comment saying so.
**Don't edit them here**: change them in kudu-common, then run `python sync.py ../kudusync` there and commit both repos.
The build fails when a copy differs from kudu-common. App-specific details go in `Core/AppDetails.cs`.

## Releasing

1. Raise `<Version>` in `src/KUDUSYNC/KUDUSYNC.csproj` (and `MyAppVersion` in `installer/KUDUSYNC.iss`).
2. Commit and push to `main`.
3. GitHub Actions (`.github/workflows/build.yml`, Windows) tests and builds the app. When no release exists yet for that
   version it creates the `v` tag and publishes the installer and portable zip on the Releases page, plus a copy named
   `KUDUSYNC-setup.exe` that the README's download button links to (`releases/latest/download/KUDUSYNC-setup.exe`).
   Pushes that keep the same version only build.
