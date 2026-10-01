# Nax-Copy

A replacement for Explorer's copy/move, built for folders with many small files. It takes over Ctrl+V and
drag-and-drop in Explorer. Personal project, Windows 11 x64.

## Status (0.1.0, 2026-09-28)

| Part | State |
|---|---|
| `src/NaxCopy.Core` — copy engine, hand-off pipe, job queue, settings | Working, 36 smoke tests |
| `src/NaxCopy` — WinUI app (`NaxCopy.exe`) | Working: job cards, pause / cancel / start now, conflict dialog, error list, retry failed, settings, German + English |
| `src/NaxCopy.Cli` — `nxcopy.exe` | Working: `copy`, `move`, `media`, `serve` |
| `shellext/handler` — Explorer handler (`NaxCopyShell.dll`, C++) | Working; verified in explorer.exe for Ctrl+C/V, Ctrl+X/V, left and right drag |
| `shellext/probe` — logging-only test handler | Test tool used to prove the mechanism |
| `installer/NaxCopy` — WiX MSI | One MSI; setup UI in English, German on German Windows (embedded language transform, `tools/Merge-LanguageMsi.ps1`) |

Not built yet: starting a job from inside the app (file pickers), speed limit, job history, HDD read-side tuning.

## Why Explorer is slow on small files — measured

20,000 files of 1–32 KB (325 MB), 2026-09-27, Bitdefender Endpoint Security active:

| Method | C: NVMe → D: RAID0 SSD | C: NVMe → F: USB HDD |
|---|---|---|
| Explorer copy engine (`Shell.Application.CopyHere`) | 155 files/s | – |
| `Copy-Item` | 698 | – |
| robocopy /MT:1 | 771 | 347 |
| robocopy /MT:8 | 2,211 | 588 |
| robocopy /MT:16 | 2,726 | – |
| nxcopy, 1 worker | 780 | 331 |
| nxcopy, 8 workers | 2,638 | 656 |
| nxcopy, 16 workers | 2,601 | 736 |
| nxcopy, 32 workers | 2,910 | – |

Explorer's own per-file overhead costs ~5×; parallel copies add another ~3×. Reads from an HDD are not measured yet
(the test data sat in the file cache).

End to end through Explorer (installed-style build): first Ctrl+V with Nax-Copy not running → process after 0.25 s,
window after 1.5 s, 5,001 files (640 MB) C: → D: done after 3.1 s including start-up. Hand-off to a running
instance: 14 ms.

## Engine

- Plans first (one enumeration pass), creates the whole folder tree, then copies files with `CopyFile2` on
  dedicated threads: small files many at a time, files ≥ 16 MB few at a time with progress callbacks and
  `COPY_FILE_NO_BUFFERING`. Worker counts come from the drive type (`IOCTL_STORAGE_QUERY_PROPERTY` seek penalty).
- Conflicts: ask / replace / replace if newer / skip / keep both, with "apply to all". Read-only and hidden targets are handled.
- Errors are collected and the job continues; sharing violations are retried. Pause, resume and cancel work mid-file.
- Verification (optional; always on for cross-drive moves before the source is deleted): XXH128 of the source and of
  the copy read back with `FILE_FLAG_NO_BUFFERING`, so the copy is read from the disk rather than from the cache.
- Same-drive moves are renames. Folder timestamps and attributes are set after the files. Junctions and directory
  symlinks are not followed. Paths longer than 260 characters work.
- Queue: jobs that share a physical disk run one after another ("Start now" overrides); others run side by side.

## Explorer takeover

1. `NaxCopyShell.dll` is an `IContextMenu` registered under `Drive`, `Directory` and `Folder` `\shellex\DragDropHandlers`
   (the mechanism of Ultracopier's catchcopy and TeraCopy). Explorer builds a drop menu for every paste and every
   drop and runs its default item. The handler adds "Mit Nax-Copy hierher kopieren / verschieben" and makes it the
   default — only for real files on local drives, and not for moves within one volume (Explorer renames instantly
   and keeps Ctrl+Z). Zip contents, phones, network paths and Alt+drag (create shortcut) stay with Explorer.
   Targets that need administrator rights are taken over too (see "Elevation" below).
2. On a background thread (Explorer never waits) the DLL connects to `\\.\pipe\NaxCopy-<session>`, starting
   `NaxCopy.exe --background` if nothing listens, sends the paths and waits ≤ 5 s for a one-byte acknowledgement.
   Only the current user can open the pipe; it doubles as the single-instance check.
3. If Nax-Copy can't be reached, the same operation runs through Explorer's own engine (`IFileOperation`), so a paste
   is never lost (verified: 1.7 s with the app unreachable).

Switch off in Settings, or `HKCU\Software\NaxCopy\ExplorerIntegration` = 0. Diagnostics:
`HKCU\Software\NaxCopy\ShellLog` = 1 → `%LOCALAPPDATA%\NaxCopy\shell.log` (DLL builds after the installed 0.1.0).

Verified on Windows 11 26200 with the probe and the real handler, in explorer.exe: Ctrl+C/V (default item 1
"Hierher kopieren"), Ctrl+X/V (item 2), left drag within a drive (move → left to Explorer), left drag to another
drive (copy → Nax-Copy), right drag (menu shows the Nax-Copy items).

## Elevation (like TeraCopy's admin mode)

Nax-Copy runs unelevated. When a job's target isn't writable for the user (C:\Program Files …) or a move's
originals can't be deleted (`FolderAccess.NeedsElevation`), the running instance starts a second `NaxCopy.exe`
through UAC (`runas`) for that one job; declining shows a failed card, "Fehlgeschlagene wiederholen" asks again.

- The job goes to the elevated process as `%LOCALAPPDATA%\NaxCopy\jobs\<guid>.json` plus its SHA-256 on the
  command line (`ElevatedJob`). The elevated process hashes the bytes it read, refuses a mismatch, and deletes the file:
  it runs exactly the job the user approved, even though the file is user-writable.
- The elevated instance opens no pipe and accepts nothing else. Otherwise any process of the user could drive an
  elevated copier without a UAC prompt. So every protected job gets its own prompt, and its own window titled
  "Nax-Copy (Administrator)".
- Verified 2026-10-01: paste into an admin-only folder → hand-off → UAC → elevated window → 3 files copied, owned by
  Administrators; an unelevated start with valid `--elevated` arguments is refused.

## Build and test

```
dotnet build NaxCopy.slnx -c Debug
dotnet run --project tests/NaxCopy.Core.SmokeTests -- --second-volume D:\Data
pwsh tools/Build-NaxCopy.ps1 [-Version x.y.z]          # tests, publish, DLL, the MSI -> artifacts\installer
pwsh tools/Build-ShellExt.ps1 -Name handler -OutputName NaxCopyShell   # needs VS Build Tools (C++ workload)
pwsh tools/Register-Shell.ps1 -AppPath <NaxCopy.exe>   # dev: register the DLL for the current user (overrides the installed one)
pwsh tools/Register-Shell.ps1 -Unregister
pwsh tools/Bench.ps1 -Source <folder with many small files> -DestRoot <empty folder>
python tools/strings.py                                # regenerates Strings/*/Resources.resw — edit strings.py, not the .resw
pwsh tools/Make-Icon.ps1                               # app icon and installer images
```

## Release

`.github/workflows/release.yml` builds on every push to `main` (workflow artifact) and, when a GitHub release is
published, attaches the MSI, a portable zip (app + CLI, no Explorer takeover) and `SHA256SUMS.txt` to it.

1. Bump the version in `src/NaxCopy/NaxCopy.csproj`, `src/NaxCopy.Cli/NaxCopy.Cli.csproj`,
   `installer/NaxCopy/NaxCopy.Installer.wixproj`, `tools/Build-NaxCopy.ps1` and the fallback in `.github/workflows/release.yml`.
2. Add a `CHANGELOG.md` entry, commit "Release Nax-Copy x.y.z", push `main`.
3. `git tag -a vX.Y.Z -m "Nax-Copy X.Y.Z"`, `git push origin vX.Y.Z`,
   `gh release create vX.Y.Z --title "Nax-Copy X.Y.Z" --notes-file <changelog section>` — publishing triggers the upload.

Pitfalls:
- The CLI is `nxcopy.exe`, not `naxcopy.exe`: file names are case-insensitive, and in the shared install folder it
  overwrote `NaxCopy.exe`/`.dll`. `Build-NaxCopy.ps1` now checks that `NaxCopy.exe` is the app.
- Explorer keeps `NaxCopyShell.dll` loaded. Never let an installer close Explorer: in 0.1.4 the Restart Manager
  option "close applications" shut down the shell but couldn't restart it (elevated installer vs. the user's
  Explorer: "Application SID does not match Conductor SID") — no taskbar until explorer.exe was killed and restarted.
  Since 0.1.5: Restart Manager disabled, no FilesInUse dialog (ICE20 suppressed), `REBOOT=ReallySuppress`, and
  `MajorUpgrade` after `InstallExecute`, so the old version's removal doesn't delete the shared DLL. Keep component
  GUIDs stable (especially `ExplorerHandler`), or the old version's removal will delete files again. A DLL in use is
  replaced at the next restart. For development, `Register-Shell.ps1` copies the DLL to a new timestamped file each time.
- Don't test the Explorer takeover with simulated keystrokes while someone uses the PC: when the Explorer window
  doesn't get the foreground, Ctrl+V lands in whatever app is active. Use the shell API (`InvokeVerb('paste')`)
  in a process that stays alive long enough for the DLL's background thread.
