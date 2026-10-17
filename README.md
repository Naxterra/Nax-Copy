# Nax-Copy

A replacement for Explorer's copy/move, built for folders with many small files. It takes over Ctrl+V,
drag-and-drop and permanent deletes of folders (Shift+Del, emptying the Recycle Bin) in Explorer, and adds
"Mit Nax-Copy löschen" to the context menu for any selection. Personal project, Windows 11 x64.

## Status (0.1.12, 2026-10-17)

| Part | State |
|---|---|
| `src/NaxCopy.Core` — copy and delete engines, hand-off pipe, job queue, history, settings | Working, ~115 smoke-test checks |
| `src/NaxCopy` — WinUI app (`Nax-Copy.exe`) | Working: job cards, pause / cancel / start now, conflict dialog, error list, retry failed, history, settings, German + English |
| `src/NaxCopy.Cli` — `nxcopy.exe` | Working: `copy`, `move`, `delete`, `media`, `serve` |
| `shellext/handler` — Explorer handler (`NaxCopyShell.dll`, C++) | Working; verified in explorer.exe for Ctrl+C/V, Ctrl+X/V, left and right drag |
| `shellext/probe`, `shellext/hookprobe` — logging-only test handlers | Test tools used to prove the drop-menu and copy-hook mechanisms |
| `installer/NaxCopy` — WiX MSI | One MSI; setup UI in English, German on German Windows (embedded language transform, `tools/Merge-LanguageMsi.ps1`) |

Not built (not wanted): starting a job from inside the app (file pickers), speed limit.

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

Explorer's own per-file overhead costs ~5×; parallel copies add another ~3×. Reads from the USB HDD with a cold cache
(standby list purged before each run, 2026-10-17, F: → C:): 1 worker 579–634 files/s, 4: 1,463–1,585,
8: 1,710–1,822, 16: 1,566–1,804. Eight is the best for reading as well, and what Nax-Copy uses for hard disks.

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
  Both are read at the same time unless they share a hard disk. The card shows the check ("Prüfe Kopie: 6,2 GB von
  17,5 GB") with its own speed, and the bar and remaining time include it.
- Moves decide per item: an item on the destination's drive is renamed, others are copied, verified and deleted (a
  move from C: and D: to D: does both). Moves between drives keep creation times, like Windows' own move; copies get
  new ones, also like Windows. Folder timestamps and attributes are set after the files. Paths longer than 260 work.
- Links: junctions and directory symlinks inside a folder are not followed. A selected one is followed by a copy (as
  Explorer does) but refused by a move between drives, which would otherwise copy its target's files and delete them
  through the link; a move within the drive renames the link itself.
- Replacing an existing file copies to `<name>.naxcopy-tmp` and renames it over the original at the end, so a copy that
  stops half way leaves the original intact.
- A drive that disappears (USB disk unplugged, not ready) holds the job: the card shows "Wartet auf Laufwerk F:", and
  the file starts over once the drive is back. Cancel ends the job.
- Queue: jobs that share a physical disk run one after another ("Start now" overrides); others run side by side.
  Every drive a job touches counts, not only the first item's.
- History: each finished job is appended to `%LOCALAPPDATA%\NaxCopy\history.jsonl` (newest 1,000 kept); "Verlauf"
  in the window lists them with counts, time and the first errors.

## Explorer takeover

1. `NaxCopyShell.dll` is an `IContextMenu` registered under `Drive`, `Directory` and `Folder` `\shellex\DragDropHandlers`
   (the mechanism of Ultracopier's catchcopy and TeraCopy). Explorer builds a drop menu for every paste and every
   drop and runs its default item. The handler adds "Mit Nax-Copy hierher kopieren / verschieben" and makes it the
   default — only for real files on local drives, and not for moves within one volume (Explorer renames instantly
   and keeps Ctrl+Z). Zip contents, phones, network paths and Alt+drag (create shortcut) stay with Explorer.
   Targets that need administrator rights are taken over too (see "Elevation" below).
2. On a background thread (Explorer never waits) the DLL connects to `\\.\pipe\NaxCopy-<session>`, starting
   `Nax-Copy.exe --background` if nothing listens, sends the paths and waits ≤ 5 s for a one-byte acknowledgement.
   Only the current user can open the pipe; it doubles as the single-instance check.
3. If Nax-Copy can't be reached, the same operation runs through Explorer's own engine (`IFileOperation`), so a paste
   is never lost (verified: 1.7 s with the app unreachable).

Switch off in Settings, or `HKCU\Software\NaxCopy\ExplorerIntegration` = 0. Diagnostics:
`HKCU\Software\NaxCopy\ShellLog` = 1 → `%LOCALAPPDATA%\NaxCopy\shell.log` (DLL builds after the installed 0.1.0).

Verified on Windows 11 26200 with the probe and the real handler, in explorer.exe: Ctrl+C/V (default item 1
"Hierher kopieren"), Ctrl+X/V (item 2), left drag within a drive (move → left to Explorer), left drag to another
drive (copy → Nax-Copy), right drag (menu shows the Nax-Copy items).

## Permanent deletes (0.1.6)

The same DLL is also a copy hook (`ICopyHookW`, `Directory\shellex\CopyHookHandlers\NaxCopy`). The shell calls it for
every folder it is about to delete, after the user confirmed; answering IDNO skips just that folder — no error, the
rest of the operation continues. Behaviour verified with `shellext/hookprobe` (2026-10-02):

- Shift+Del: top folders arrive without FOF_ALLOWUNDO → handed to Nax-Copy (mode 2, magic `NXC2`), IDNO.
- Delete to the Recycle Bin: top folders arrive with FOF_ALLOWUNDO and nothing below them → left to Explorer (undo).
- Too big for the Recycle Bin: the top folder arrives with FOF_ALLOWUNDO *before* Explorer asks; only after "Ja" do
  its subfolders arrive (Explorer recursing = deleting permanently). The hook takes those over; Explorer deletes the
  folder's own files and leaves the folder, which the job removes once it is empty.
- Recycle Bin (delete an item there, or "Empty Recycle Bin", 0.1.7): each item's content folder
  `X:\$RECYCLE.BIN\<SID>\$R…` arrives without FOF_ALLOWUNDO → taken over; the job then deletes its record `$I…`
  (without it the record stays as an invisible orphan). Declined, Explorer keeps both. Nothing *inside* an item is
  taken over. Bin items that are files never reach a copy hook and stay with Explorer.
- Only in explorer.exe and only for operations with a window: other programs that delete through the shell expect the
  folder to be gone when the call returns. Real folders on local drives only; never a drive root.
- The app collects what arrives within 400 ms of the previous folder into one job per parent folder (a batch waits at
  most 2 s). Deletes use their own magic `NXC2`: 0.1.5 and older read any mode but 1 as a copy, so they must refuse
  a delete (then Explorer deletes itself).
- "Explorer is recursing" is decided from folders the hook left to Explorer earlier in the same progress window. Each
  remembered folder carries its file ID (0.1.12): a folder recycled and created again at the same path is a different
  folder, so recycling something inside it is never mistaken for a permanent delete.
- Accepted hand-offs count as in flight until they are in the queue; the window doesn't close by itself and the process
  doesn't exit meanwhile (a delete Explorer already skipped would otherwise be lost).

**"Mit Nax-Copy löschen"** (0.1.12): a context-menu verb for files and folders
(`AllFilesystemObjects\shell\NaxCopy.Delete`, `DelegateExecute` = `IExecuteCommand` in the same DLL, `MultiSelectModel`
Player). It hands the whole selection over (mode 3); Nax-Copy asks ("N Elemente endgültig löschen?", Cancel is the
default) and deletes permanently. If Nax-Copy can't be reached nothing is deleted. On Windows 11 it is in the classic
menu ("Weitere Optionen anzeigen"); the new menu only lists packaged extensions. This is the way to delete *files*
with Nax-Copy: the copy hook never sees them.

Engine (`CopyJob.Delete.cs`): one enumeration pass, folder by folder so an unreadable folder is reported as itself
("access denied") instead of as its parent's "not empty" (junctions and links are removed, never followed), files on
16 workers taking 32 consecutive items at a time (one folder's lock per worker, not all on one), folders deepest level
first, each item one open + POSIX delete ignoring read-only (`FileDispositionInfoEx`), classic DeleteFile on FAT.
A folder Explorer leaves behind (too big for the Recycle Bin) is waited for as long as Explorer keeps deleting in it;
if it still has content after 15 s without change it is an error, not a note. "Retry" deletes exactly the items that
failed (through UAC if they failed with "access denied"), then their folders if empty, never what was added since.

**Virus scanner:** Bitdefender checks every file an unsigned program opens for deletion, ~2.5 ms each, one at a time
for the whole PC — unless the program's own process tree created the file. Measured on D: with files created by an
unrelated process: Explorer's engine 2,000–2,400 items/s, `nxcopy delete` 370–450 at any worker count. With
`%ProgramFiles%\Nax-Copy\Nax-Copy.exe` excluded as a **process** (On-access, ATC/IDS, Ransomware remediation; a
*file* exclusion does nothing here), deleting the 10,000 originals of a move took no measurable extra time.
`tools/Bench-Delete.ps1` creates its test files through WMI for that reason.

## Elevation (like TeraCopy's admin mode)

Nax-Copy runs unelevated. When a job's target isn't writable for the user (C:\Program Files …) or a move's
originals can't be deleted (`FolderAccess.NeedsElevation`), the running instance starts a second `Nax-Copy.exe`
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
pwsh tools/Register-Shell.ps1 -AppPath <Nax-Copy.exe>   # dev: register the DLL for the current user (overrides the installed one)
pwsh tools/Register-Shell.ps1 -Unregister
pwsh tools/Bench.ps1 -Source <folder with many small files> -DestRoot <empty folder>
pwsh tools/Bench-Delete.ps1 -Root <empty folder>                # delete: Explorer's engine vs nxcopy delete
pwsh tools/Register-HookProbe.ps1 [-Answer 7] [-ChildAnswer 7]    # logging copy hook (HKCU) for delete experiments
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
  overwrote `NaxCopy.exe`/`.dll`. `Build-NaxCopy.ps1` now checks that `Nax-Copy.exe` is the app.
- Explorer keeps `NaxCopyShell.dll` loaded. Never let an installer close Explorer: in 0.1.4 the Restart Manager
  option "close applications" shut down the shell but couldn't restart it (elevated installer vs. the user's
  Explorer: "Application SID does not match Conductor SID") — no taskbar until explorer.exe was killed and restarted.
  Since 0.1.5: Restart Manager disabled, no FilesInUse dialog (ICE20 suppressed), `REBOOT=ReallySuppress`, and
  `MajorUpgrade` after `InstallExecute`, so the old version's removal doesn't delete the shared DLL. Keep component
  GUIDs stable (especially `ExplorerHandler`), or the old version's removal will delete files again. A DLL in use is
  replaced at the next restart. For development, `Register-Shell.ps1` copies the DLL to a new timestamped file each time.
- Never `New-Item HKCU:\Software\NaxCopy -Force`: on an existing registry key it recreates the key and wipes its values
  and subkeys (it deleted the dev AppPath in a test, and the installer's `Installer\StartMenuShortcut` key path).
- Explorer reads CopyHookHandlers once, when it starts: after the first install of the hook (0.1.6), the takeover
  started only after an Explorer restart.
- Testing the copy hook outside Explorer: `HKCU\Software\NaxCopy\DeleteHookTestProcess` = the test exe's file name.
  The shell's "permanently delete?" dialog can't be pressed through UI Automation (its buttons are plain panes); use
  FOF_NOCONFIRMATION with the progress window instead. The "too big for the Recycle Bin" question has real buttons.
- Don't test the Explorer takeover with simulated keystrokes while someone uses the PC: when the Explorer window
  doesn't get the foreground, Ctrl+V lands in whatever app is active. Use the shell API (`InvokeVerb('paste')`)
  in a process that stays alive long enough for the DLL's background thread.
