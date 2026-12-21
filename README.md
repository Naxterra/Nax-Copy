# Nax-Copy

Nax-Copy replaces Explorer's copy and move, and it is built for folders with many small files. It takes over Ctrl+V, drag and drop and permanent Shift+Del folder deletes in Explorer, and it adds "Mit Nax-Copy löschen" and "Papierkorb mit Nax-Copy leeren" to the context menu. It is a personal project for Windows 11 x64.

## Status (0.1.19)

| Part | State |
|---|---|
| `src/NaxCopy.Core`: copy and delete engines, hand-off pipe, job queue, history, settings, scheduled syncs | Working, covered by the smoke tests |
| `src/NaxCopy`: WinUI app (`Nax-Copy.exe`) | Working: job cards, pause, cancel, start now, conflict dialog, error list, retry failed, history, scheduled syncs, settings, German and English |
| `src/NaxCopy.Cli`: `nxcopy.exe` | Working: `copy`, `move`, `delete`, `empty-recycle-bin`, `media`, `serve` |
| `shellext/handler`: Explorer handler (`NaxCopyShell.dll`, C++) | Working, verified in explorer.exe for Ctrl+C/V, Ctrl+X/V, left drag, right drag, permanent deletes, and context-menu delete |
| `shellext/probe`, `shellext/hookprobe`: logging-only test handlers | Test tools that proved the drop-menu and copy-hook mechanisms |
| `installer/NaxCopy`: WiX MSI | One MSI with an English setup UI, and a German one on German Windows (embedded language transform, `tools/Merge-LanguageMsi.ps1`) |

Two things are deliberately not built: starting a job from inside the app (file pickers) and a speed limit.

## Why Explorer is slow on small files

These rates were measured on 2026-09-27 with 20,000 files of 1 to 32 KB (325 MB in total), with a virus scanner active.

| Method | NVMe SSD to SSD array | NVMe SSD to USB hard disk |
|---|---|---|
| Explorer copy engine (`Shell.Application.CopyHere`) | 155 files/s | not measured |
| `Copy-Item` | 698 | not measured |
| robocopy /MT:1 | 771 | 347 |
| robocopy /MT:8 | 2,211 | 588 |
| robocopy /MT:16 | 2,726 | not measured |
| nxcopy, 1 worker | 780 | 331 |
| nxcopy, 8 workers | 2,638 | 656 |
| nxcopy, 16 workers | 2,601 | 736 |
| nxcopy, 32 workers | 2,910 | not measured |

Explorer's own overhead per file costs about a factor of five, and parallel copies add about another factor of three. Reading from a USB hard disk with a cold cache (the standby list was purged before each run) reached 579 to 634 files/s with one worker, 1,463 to 1,585 with four, 1,710 to 1,822 with eight and 1,566 to 1,804 with sixteen. Eight workers are therefore the best for reading as well, and that is what Nax-Copy uses for hard disks.

Measured end to end through Explorer with an installed build, the first Ctrl+V with Nax-Copy not running starts the process after 0.25 s and shows the window after 1.5 s, and 5,001 files (640 MB) between two SSDs are done after 3.1 s including the start. A hand-off to an instance that is already running takes 14 ms.

## Engine

- The engine plans first (one enumeration pass), creates the whole folder tree and then copies the files with `CopyFile2` on dedicated threads. Small files are copied many at a time, and files of 16 MB and more are copied few at a time with progress callbacks and `COPY_FILE_NO_BUFFERING`. The worker counts come from the drive type (the seek penalty reported by `IOCTL_STORAGE_QUERY_PROPERTY`).
- Conflicts can be answered with ask, replace, replace only changed files, replace if newer, skip or keep both, each for the whole job if wanted. "Replace only changed files" replaces a target whose size or modification time differs and skips an equal one, and in a move it deletes the original of an equal file after comparing the contents. Read-only and hidden targets are handled.
- Errors are collected and the job continues, and sharing violations are retried. Pause, resume and cancel work in the middle of a file.
- Verification is optional, and it is always on for moves between drives before the source is deleted. It compares the XXH128 of the source with the XXH128 of the copy, which is read back with `FILE_FLAG_NO_BUFFERING` so that it comes from the disk and not from the cache. For large files, both are read at the same time unless they share a hard disk. Small files are read one after the other, which was faster for them. The card shows the check ("Prüfe Kopie: 6,2 GB von 17,5 GB") with its own speed, and the bar and the remaining time include it.
- A move decides per item. An item on the destination's drive is renamed, and the others are copied, verified and deleted, so a move from two drives onto one of them does both. Moves between drives keep the creation times, as Windows' own move does, while copies get new ones, also as in Windows. Folder timestamps and attributes are set after the files, and paths longer than 260 characters work.
- Paths are compared by what they really lead to. Two paths to the same file through a SUBST drive letter, a junction or a second mount point are recognised by the volume serial number and the file ID, so a move onto the same file never deletes the only copy, and a folder is never copied into itself through another name.
- Junctions, directory symbolic links and file symbolic links inside a folder are not followed, and each one is listed on the card as not copied. A move deletes its originals only through a handle on the folder it planned, so a folder replaced by a junction in the meantime can't redirect the delete. A selected link is followed by a copy (as Explorer does) but refused by a move between drives, which would otherwise copy its target's files and delete them through the link. A move within a drive renames the link itself.
- Large files and every file that replaces an existing one are written under a unique temporary name next to the target (`<name>.naxcopy-1a2b3c4d.tmp`) and renamed to the real name only when they are complete. A copy that is cancelled, killed or interrupted by a power loss therefore never leaves a damaged large file under the real name, and a replaced original stays intact until the new copy is whole. Small files without a conflict are copied directly, because the rename cost 60% of the small-file rate.
- A drive that disappears (a USB disk that is unplugged or not ready) holds the job. The card shows "Wartet auf Laufwerk F:", and the file starts over once the drive is back. If a small file was cut off, the file at its target afterwards counts as copied when it equals the source, is replaced under the policy "replace", and is otherwise left alone and reported as an error, because it may be the incomplete copy or someone else's file. Cancel ends the job.
- "Retry failed" copies only the failed items again. It replaces without asking only the files that the earlier attempt created itself, and every other existing file goes through the normal conflict question.
- Jobs that share a physical disk run one after another ("Start now" overrides that), and the others run side by side. Every drive a job touches counts, not only the drive of the first item.
- The settings dialog can export its settings to a JSON file and import them again (`SettingsTransfer`). The file names its format ("Nax-Copy settings") and version. An import fills the dialog without saving, a value the file leaves out keeps what the dialog shows, and a file of another format, a newer version or with an unknown value is refused as a whole.
- Each finished job is appended to `%LOCALAPPDATA%\NaxCopy\history.jsonl`, which keeps the newest 1,000 jobs. "Verlauf" in the window lists them with their counts, times and first errors.

## Scheduled syncs

A schedule keeps a copy of folders and files up to date in a destination folder at a set time on chosen days, for example on a cloud drive. With a single folder, the destination becomes the copy of that folder: its files and subfolders go straight into it, not into a subfolder with the folder's name. With several folders and files, each goes into the destination under its own name, and two sources of the same name, or one inside another, are refused. The layout is decided when a schedule is created or gets a new destination, and kept afterwards, so adding or removing a source never moves the existing copy: a schedule that copies one folder's contents straight into the destination refuses a second source. Folder names to leave out (such as `$Temp`, with `*` and `?` as wildcards) are skipped with everything in them at any depth below the chosen folders, but a chosen folder itself is never skipped. The schedules are kept in `%LOCALAPPDATA%\NaxCopy\schedules.json` and edited under "Zeitpläne" in the window (`SchedulesDialog`).

- A run copies only new and changed files ("replace only changed files"), and it never deletes anything at the destination. A file deleted by mistake in the folder therefore survives in the copy, while a file changed in the folder replaces its copy at the next run, as any change does. A schedule whose destination lies inside its folder, or the other way round, is refused.
- Saving a schedule creates a task named "Nax-Copy Sync <id>" in the Windows Task Scheduler for the current user (`schtasks /Create /XML`), without administrator rights and only while the user is signed in. The task starts `Nax-Copy.exe --run-schedule <id>`, also when Nax-Copy is closed, and a run missed while the PC was off follows as soon as possible (`StartWhenAvailable`).
- A run opens no window and no hand-off pipe and ends by itself when the sync finished without errors. Only when something failed does the window open with the job card. Every run appears in the history.
- An uninstall runs `Nax-Copy.exe --remove-schedules` as the uninstalling user before the program files go, which deletes that user's "Nax-Copy Sync" tasks. Upgrades keep them.

## Explorer takeover

1. `NaxCopyShell.dll` is an `IContextMenu` registered under `Drive`, `Directory` and `Folder` `\shellex\DragDropHandlers`, which is the mechanism that Ultracopier's catchcopy and TeraCopy use. Explorer builds a drop menu for every paste and every drop and runs its default item. The handler adds "Mit Nax-Copy hierher kopieren" and "Mit Nax-Copy hierher verschieben" and makes the matching one the default, but only for real files on local drives and not for moves within one volume (Explorer renames those instantly and keeps Ctrl+Z). Zip contents, phones, network paths and Alt+drag (create shortcut) stay with Explorer. Targets that need administrator rights are taken over too (see "Elevation" below).
2. On a background thread, so that Explorer never waits, the DLL connects to `\\.\pipe\NaxCopy-<session>`, starts `Nax-Copy.exe --background` if nothing listens, sends the paths and waits up to 5 s for a one-byte acknowledgement. Only the current user can open the pipe, and the pipe doubles as the single-instance check. The client allows the server to identify it but not to act as the user, and it sends nothing unless the server runs as the same user and is the installed `Nax-Copy.exe`. Once it has read the answer, the client confirms it with one more byte, and Nax-Copy acts only then, so an answer that arrives after the client gave up never makes Explorer and Nax-Copy both do the work.
3. If Nax-Copy can't be reached, the same operation runs through Explorer's own engine (`IFileOperation`), so a paste is never lost.

The takeover can be switched off in the settings or with `HKCU\Software\NaxCopy\ExplorerIntegration` = 0. For diagnostics, `HKCU\Software\NaxCopy\ShellLog` = 1 writes `%LOCALAPPDATA%\NaxCopy\shell.log`.

## Permanent deletes

The same DLL is also a copy hook (`ICopyHookW`, `Directory\shellex\CopyHookHandlers\NaxCopy`). The shell calls it for every folder it is about to delete, after the user confirmed. Answering IDNO skips just that folder without an error, and the rest of the operation continues. The behaviour was verified with `shellext/hookprobe` on 2026-10-02.

- With Shift+Del, the top folders arrive without FOF_ALLOWUNDO. They are handed to Nax-Copy (mode 2, magic `NXC2`), and the hook answers IDNO.
- With a delete to the Recycle Bin, the top folders arrive with FOF_ALLOWUNDO and nothing below them. They are left to Explorer, so undo keeps working.
- When a folder is too big for the Recycle Bin, it arrives with FOF_ALLOWUNDO before Explorer asks, and after "Ja" its subfolders arrive with FOF_ALLOWUNDO too. Up to 0.1.13 the hook took those subfolders over. Since 0.1.14 it leaves everything with FOF_ALLOWUNDO to Explorer, because a folder and its own subfolder selected together and recycled look exactly the same, and taking those over would delete something permanently that should have gone to the Recycle Bin. Explorer then deletes the too-big folder itself, after the user agreed.
- Deleting inside the Recycle Bin and Explorer's built-in "Empty Recycle Bin" stay with Explorer, because the shell never calls copy hooks for files and taking over only folders split emptying across two windows. Instead, Nax-Copy adds "Empty Recycle Bin with Nax-Copy" ("Papierkorb mit Nax-Copy leeren") to the Recycle Bin's context menu (mode 4, `NXC2`), which collects both files and folders plus orphan `$I` records across local Recycle Bins, shows their original paths for confirmation, deletes them together, and refreshes the Recycle Bin icon (`SHUpdateRecycleBinIcon`).
- The hook works only in explorer.exe and only for operations with a window, because other programs that delete through the shell expect the folder to be gone when the call returns. It takes over only real folders on local drives, and never a drive root. It waits at most 5 s for a cold start of Nax-Copy, 1 s for sending and 3 s for the answer, and if Nax-Copy doesn't answer in time, Explorer deletes the folder itself.
- The app collects what arrives within 400 ms of the previous folder into one job per parent folder, and a batch waits at most 2 s. Deletes use their own magic `NXC2`, because 0.1.5 and older read any mode but 1 as a copy and must refuse a delete (Explorer then deletes the folder itself).
- The hook still remembers the folders it left to Explorer in the same operation (the same window and the same thread, within 15 minutes, each with its file ID). It needs them for the Recycle Bin, where it takes over whole items only and never something inside one.
- Accepted hand-offs count as in flight until they are in the queue. Meanwhile the window doesn't close by itself and the process doesn't exit, because a delete that Explorer already skipped would otherwise be lost. Once Nax-Copy has decided to close, and while it asks whether to close with jobs running, it refuses new hand-offs, so Explorer does that work itself.

**"Mit Nax-Copy löschen"** is a context-menu verb for files and folders (`AllFilesystemObjects\shell\NaxCopy.Delete`, with `DelegateExecute` = `IExecuteCommand` in the same DLL and `MultiSelectModel` = Player). It hands the whole selection over (mode 3). Nax-Copy asks first ("N Elemente endgültig löschen?", with Cancel as the default) and then deletes permanently. If Nax-Copy can't be reached, nothing is deleted. On Windows 11 the verb is in the classic menu ("Weitere Optionen anzeigen"), because the new menu lists only packaged extensions. This is the way to delete files with Nax-Copy, since the copy hook never sees them.

The delete engine (`CopyJob.Delete.cs`) enumerates once, folder by folder, so that an unreadable folder is reported as itself ("access denied") and not as its parent's "not empty". Junctions and links are removed and never followed. The files are deleted on 16 workers that take 32 consecutive items at a time, so that each worker mostly holds one folder's lock, and the folders follow level by level, deepest first. Each item is deleted by name relative to a handle on its parent folder, and that parent is checked against the identity it had when the delete was planned, so a folder that was replaced by a junction in the meantime can't redirect the delete outside the selection. Each delete is one open and a POSIX delete that ignores the read-only attribute (`FileDispositionInfoEx`), falling back to `FileDispositionInfo` (clearing read-only attributes through the reopened handle when needed). A folder that Explorer leaves behind (too big for the Recycle Bin) is waited for as long as Explorer keeps deleting in it, and if it still has content after 15 s without change, that is an error and not a note. "Retry" deletes exactly the items that failed (through UAC if they failed with "access denied") and then their folders if they are empty, and never what was added since.

Some virus scanners check every file that an unsigned program opens for deletion, at about 2.5 ms per file and one file at a time for the whole PC, unless the program's own process tree created the file. In such a measurement, Explorer's engine deleted 2,000 to 2,400 items/s and `nxcopy delete` 370 to 450 at any worker count. With `Nax-Copy.exe` excluded as a process in the scanner (a file exclusion doesn't help), deleting the 10,000 originals of a move took no measurable extra time. `tools/Bench-Delete.ps1` creates its test files through WMI for that reason.

## Elevation

Nax-Copy runs without administrator rights. When a job's target isn't writable for the user (C:\Program Files, for example) or a move's originals can't be deleted (`FolderAccess.NeedsElevation`), the running instance starts a second `Nax-Copy.exe` through UAC (`runas`) for that one job. Declining shows a failed card, and "Fehlgeschlagene wiederholen" asks again. A delete that needs administrator rights and that the user hasn't confirmed inside Nax-Copy shows the delete question with a UAC hint first.

- The job goes to the elevated process as `%LOCALAPPDATA%\NaxCopy\jobs\<guid>.json`, with its SHA-256 on the command line (`ElevatedJob`). The elevated process accepts only a file with a job file's name directly inside a jobs folder, without links, reads and deletes it through one handle, hashes the bytes it read, and refuses a mismatch without deleting anything. It therefore runs exactly the job the user approved, even though the file is writable for the user. When the UAC prompt is approved with another administrator's password, the elevated process has another profile and reads the job from the invoking user's jobs folder.
- The elevated instance opens no pipe and accepts nothing else, because otherwise any process of the user could drive an elevated copier without a UAC prompt. Every protected job therefore gets its own prompt and its own window, titled "Nax-Copy (Administrator)". A Nax-Copy that the user starts with "Run as administrator" opens no pipe either, and the Explorer extension refuses a pipe server with more rights than Explorer.

The command line (`Nax-Copy.exe copy|move <sources…> <destination>` and `Nax-Copy.exe delete <paths…>`) takes only full paths, and a delete from it asks first.

## Build and test

```
dotnet build NaxCopy.slnx -c Debug
dotnet run --project tests/NaxCopy.Core.SmokeTests -- --second-volume <folder on another drive>
pwsh tools/Build-NaxCopy.ps1 [-Version x.y.z] [-SecondVolume <folder>]   # tests, publish, DLL and the MSI in artifacts\installer
pwsh tools/Build-ShellExt.ps1 -Name handler -OutputName NaxCopyShell [-Dev]   # needs the VS Build Tools with the C++ workload
pwsh tools/Register-Shell.ps1 -AppPath <Nax-Copy.exe>   # development: builds the dev DLL and registers it for the current user
pwsh tools/Register-Shell.ps1 -Unregister
pwsh tools/Bench.ps1 -Source <folder with many small files> -DestRoot <empty folder>
pwsh tools/Bench-Delete.ps1 -Root <empty folder>   # delete: Explorer's engine against nxcopy delete
pwsh tools/Register-HookProbe.ps1 [-Answer 7] [-ChildAnswer 7]   # logging copy hook (HKCU) for delete experiments
py tools/strings.py   # regenerates Strings/*/Resources.resw; edit strings.py, not the .resw files
pwsh tools/Make-Icon.ps1   # app icon and installer images
```

`Build-NaxCopy.ps1` runs the cross-drive tests on another fixed NTFS drive and fails when there is none, unless `-SecondVolume` names a folder. The development DLL (`-Dev`) also honours `HKCU\Software\NaxCopy\AppPath` and `DeleteHookTestProcess`, which the installed DLL ignores.

## Release

Releases are built and uploaded locally, because there is no CI.

1. Bump the version in `src/NaxCopy/NaxCopy.csproj`, `src/NaxCopy.Cli/NaxCopy.Cli.csproj`, `installer/NaxCopy/NaxCopy.Installer.wixproj` and `tools/Build-NaxCopy.ps1`.
2. Add a `CHANGELOG.md` entry, run `pwsh tools/Build-NaxCopy.ps1`, commit "Release Nax-Copy x.y.z" and push `main`.
3. Tag with `git tag -a vX.Y.Z -m "Nax-Copy X.Y.Z"` and push the tag with `git push origin vX.Y.Z`.
4. Create the release with `gh release create vX.Y.Z artifacts/installer/NaxCopy-Setup-x64.msi --title "Nax-Copy X.Y.Z" --notes-file <changelog section>`.

Pitfalls:

- The CLI is `nxcopy.exe` and not `naxcopy.exe`. File names are case-insensitive, and in the shared install folder it once overwrote `NaxCopy.exe` and `NaxCopy.dll`. `Build-NaxCopy.ps1` checks that `Nax-Copy.exe` is the app.
- Explorer keeps `NaxCopyShell.dll` loaded, and an installer must never close Explorer. In 0.1.4 the Restart Manager option "close applications" shut down the shell but couldn't restart it (an elevated installer against the user's Explorer: "Application SID does not match Conductor SID"), and the taskbar stayed gone until explorer.exe was killed and restarted. Since 0.1.5 the Restart Manager is disabled, there is no FilesInUse dialog (ICE20 is suppressed), `REBOOT=ReallySuppress` is set, and `MajorUpgrade` runs after `InstallExecute`, so that the old version's removal doesn't delete the shared DLL. Component GUIDs must stay stable (above all `ExplorerHandler`), or the old version's removal deletes files again. A DLL in use is replaced at the next restart. Since 0.1.14 the installer asks Nax-Copy itself (never Explorer) to close before it replaces files, and it never kills it. For development, `Register-Shell.ps1` copies the DLL to a new timestamped file each time.
- Never run `New-Item HKCU:\Software\NaxCopy -Force`. On an existing registry key it recreates the key and wipes its values and subkeys (it once deleted the development AppPath and the installer's `Installer\StartMenuShortcut` key path).
- Explorer reads CopyHookHandlers once, when it starts. After the first install of the hook, the takeover starts only after Explorer has been restarted.
- To test the copy hook outside Explorer, use the development DLL and set `HKCU\Software\NaxCopy\DeleteHookTestProcess` to the test exe's file name. The shell's "permanently delete?" dialog can't be pressed through UI Automation (its buttons are plain panes), so use FOF_NOCONFIRMATION with the progress window instead. The "too big for the Recycle Bin" question has real buttons.
- Don't test the Explorer takeover with simulated keystrokes while someone uses the PC. When the Explorer window doesn't get the foreground, Ctrl+V lands in whatever app is active. Use the shell API (`InvokeVerb('paste')`) in a process that stays alive long enough for the DLL's background thread.

## License

This software is under the Nax Source-Available License 1.1. You may install and use the official release builds, privately and at work, and you may read the source code. Modifying the software, redistributing it and selling it need the written permission of the owner. See [LICENSE](LICENSE).
