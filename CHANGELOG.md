# Changelog

## 0.1.19 (2026-12-26)

- "Empty Recycle Bin with Nax-Copy" no longer blocks closing the window with a false running-jobs warning while the "already empty" notice is open, brings standalone notice dialogs to the foreground (or shows an in-app dialog when the main window is already open), and ignores duplicate clicks while a confirmation is already in progress.
- Delete and Recycle Bin confirmation prompts build their preview off the UI thread and bound `$I` record reads on large selections so opening the prompt stays responsive.
- Fixed Windows Installer Error 2803 during upgrades when a locked file is detected by authoring `FilesInUse` and `MsiRMFilesInUse` in the MSI dialog table while keeping Restart Manager disabled so Explorer is never closed.
- Updated the license and installer license text to the Nax Source-Available License 1.1.

## 0.1.18 (2026-11-25)

- Explorer's built-in "Empty Recycle Bin" and deletes inside the Recycle Bin stay with Explorer so recycled files and folders never split across two progress windows, and the Recycle Bin context menu now offers "Empty Recycle Bin with Nax-Copy" ("Papierkorb mit Nax-Copy leeren") alongside `nxcopy empty-recycle-bin` to permanently remove both recycled files and folders plus their `$I` records in one job, show their original names in the confirmation prompt, and refresh the Recycle Bin icon afterwards.
- Permanent-delete permission checks inspect folder contents, so recycled or protected files request the existing administrator confirmation before deletion starts. Junction targets are not inspected, and sharing violations do not request elevation.
- Child files inside writable folders whose own permissions omit reading attributes or synchronize access are deleted through their parent folder's delete-child right without unnecessary administrator prompts, and moves across drives or into existing folders check inner permissions before copying.
- Retrying failed items now covers top-level files that could not be read during planning, jobs that failed the free-space check, elevated copy or move retries with access denied, and multi-subfolder moves where sibling subfolders were already removed.
- Verification now checks every large non-conflicting copy before renaming it to its real target name, removes unverified direct small copies if verification fails, retries transient sharing locks while opening files for hashing, falls back to buffered reads on volumes that reject unbuffered I/O, and keeps copy speed and verification progress accurate across staged replacements and unchanged-move checks.
- Unreadable directory junctions or reparse points inside a copied folder are skipped and reported individually instead of aborting the whole plan, and file-versus-folder target collisions are reported directly instead of prompting with empty target metadata.
- Elevated job loading resolves short names, SUBST drives, and profile junctions when checking job files, and scheduled sync validation catches SUBST or junction overlaps between sources and destinations.
- Closing a minimized window with running jobs restores it before asking, scheduled syncs waiting on an unplugged drive show the window so they can be cancelled, Task Scheduler errors decode OEM console text without broken umlauts, the Explorer extension honours the saved language and appears in right-drag menus for executables, the CLI handles long paths and invalid flags cleanly, and unused Windows App SDK AI and widget runtime components are no longer bundled.

## 0.1.17 (2026-11-06)

- Schedule validation rejects null sources, null exclusions, invalid paths and invalid weekdays without crashing. A null schedules document or a null schedule entry is reported as unreadable.
- Schedule overlap checks normalize separators and dot segments before comparing source and destination paths.
- Elevated job files retain the selected folder layout and exclusions. Malformed jobs are rejected, and older job files remain compatible.
- History entries wait up to 15 seconds for a temporarily locked file before giving up, reducing lost entries when several processes write or the file is busy.

## 0.1.16 (2026-10-31)

The license changed to the Nax Source-Available License 1.0. You may still install and use the app. Modifying, redistributing or selling it needs written permission.

## 0.1.15 (2026-10-30)

New:

- **"Replace only changed files"** is a new conflict choice, in the settings and as a button in the conflict question, where it applies to the whole job. A file at the target whose size or modification time differs from the source is replaced, and an equal one is skipped, so copying a folder onto an older copy of itself (to a sync folder, for example) only transfers what changed. In a move, the original of an equal file is deleted once the contents have been compared, and a file that only looks equal is replaced. On the command line it is `--conflict changed`.
- **Scheduled syncs.** "Zeitpläne" in the window lists them and creates, edits, runs and deletes them. A schedule keeps a copy of folders and files up to date in a destination folder (on a cloud drive, for example) at a set time on chosen days. A single folder's files and subfolders go straight into the destination, and with several folders and files each goes in under its own name. Folder names such as `$Temp` can be left out at any depth. Each run copies only new and changed files and never deletes anything at the destination. Windows' Task Scheduler starts the runs for the current user without administrator rights, also when Nax-Copy is closed, and catches up a run missed while the PC was off at the next sign-in. A run works without a window and opens it only when something fails, and every run appears in the history. An uninstall removes the user's schedule tasks.

## 0.1.14 (2026-10-28)

New:

- **Settings can be exported and imported** with two buttons at the bottom of the settings dialog. The file holds the conflict choice, verification, the queue per drive, closing when done, the language and the two Explorer switches. An import fills the dialog, and Save applies it. A file that isn't a Nax-Copy settings export, comes from a newer Nax-Copy or contains an unknown value is refused as a whole, with the reason in the dialog.

Fixes from a review of the whole project:

- **A job said "done" although something was missing.** A junction or directory link inside a copied or moved folder was skipped only as a note that the app never showed, so a move left the source folder with the link behind and the card still said "Fertig". Such a link is now listed as not copied, and a source folder that a move can't remove is an error too.
- **A Nax-Copy started with "Run as administrator" opened the hand-off pipe**, so any program of the user could have made it copy or delete with administrator rights without a UAC prompt. It no longer opens the pipe, and Explorer's extension refuses a Nax-Copy that has more rights than Explorer itself.
- **A move deleted its originals by path.** A folder that another program replaced by a junction between the copy and the delete could redirect the delete elsewhere. Originals are now deleted only through a handle on the very folder the move planned, and an original whose folder changed stays and is reported.
- **"Nax-Copy.exe delete D:" deleted the content of the current folder on D: without asking.** The command line now takes only full paths, and a delete from the command line asks first, like "Mit Nax-Copy löschen". The engine also refuses drive-relative paths such as "D:" itself, and hand-offs check their sources as well as their destination.
- The conflict question now has "Skip" as its default button, so an Enter typed for another program can't replace a file.
- **Folders too big for the Recycle Bin are deleted by Explorer again, not by Nax-Copy.** Their subfolders reach the copy hook with the same flag as a folder and its own subfolder that were selected together and sent to the Recycle Bin, and no signal tells the two apart. Taking them over could therefore turn a recycle into a permanent delete. Shift+Del and the Recycle Bin itself stay with Nax-Copy.
- Explorer and Nax-Copy can no longer both do a hand-off whose answer came late. The Explorer extension and a second Nax-Copy now confirm that they received the answer, and Nax-Copy drops a request whose sender gave up first. Older clients such as DiskLoom keep working as before.
- Replacing a file no longer clears its read-only, hidden and system attributes before the new copy is complete. They are cleared only right before the swap and put back if it fails, so a cancelled replace leaves the original exactly as it was.
- Retrying a delete no longer deletes a folder again with whatever was put into it since. A folder that stayed because it wasn't empty, was left by Explorer or was replaced by a link is only removed if it is empty by then, and otherwise it is reported again.
- Deleting an item in a copy of a Recycle Bin folder (a backup, for example) no longer takes the `$I` file next to it. Only the real Recycle Bin at the root of a drive is treated as one.
- File symbolic links inside a copied or moved folder are not followed any more, like junctions and directory links, and each one is listed as not copied.
- The history file can't get doubled or interleaved lines any more when the normal and the elevated Nax-Copy write at the same time, and trimming it no longer drops lines the other one had just written.
- Every build now has a file version with a fourth part, so a rebuilt package of the same release replaces all its files.
- A fresh install right after an uninstall, before Windows was restarted, is refused with a message, because the restart would otherwise delete the Explorer extension that the install had just put in place.
- When Nax-Copy is uninstalled while it is still open, it removes the user's settings, history and logs again when it closes, instead of writing them back.
- The settings import is strict: a combined or wrongly written conflict choice, a misspelled, unknown or doubled property and a version that isn't a whole number refuse the file. Export and import no longer freeze the window on a slow path, and their errors come in the Windows language.

- **A move onto the same file under another name deleted the only copy.** When the source and the target were the same file through a SUBST drive letter, a junction or a second mount point, the move "replaced" the file with itself and then deleted the original. Nax-Copy now compares the real files (volume and file ID) before it replaces anything and before it deletes an original, so such a move changes nothing, a copy makes a numbered copy, and a folder can't be copied into itself through another name.
- **A copy that was killed half way left a damaged large file under the real name.** Large files and every file that replaces an existing one are now written under a unique temporary name and renamed only when they are complete. Leftover temporary files of an earlier, killed copy are removed the next time, but never one that another copy still has open. Names that are too long for the temporary suffix get a short temporary name in the same folder.
- **"Fehlgeschlagene wiederholen" replaced the user's own files without asking.** A retry now replaces without asking only the files that the earlier attempt created itself, and every other existing file goes through the conflict question.
- **A delete into the Recycle Bin could become a permanent delete.** When a folder stayed after Explorer's "too big for the Recycle Bin" question was answered with No, a later delete inside it from the same Explorer window was taken for Explorer recursing. The copy hook now remembers folders per operation (window and thread) and for at most 15 minutes, and it forgets an operation's folders when a new top-level item arrives.
- The hand-off pipe can't be used to catch or fake hand-offs any more. Explorer's extension and a second Nax-Copy allow the server only to identify them, and they send nothing unless the server runs as the same user (and, for Explorer, is the installed `Nax-Copy.exe`).
- A delete that arrives from the copy hook is accepted only for existing folders on local drives. A delete that needs administrator rights and that the user didn't confirm inside Nax-Copy shows the delete question with a UAC hint first, so no UAC prompt can be borrowed for something the user didn't ask for.
- The elevated instance reads and deletes only a real job file directly inside a jobs folder, through one handle that doesn't follow links, and only when its hash matches. Before, it deleted whatever file its command line named. When the UAC prompt is approved with another administrator's password, the job is still found in the invoking user's jobs folder.
- The delete engine deletes each item relative to a handle on its parent folder and checks that the folder is still the one it planned. A folder that was replaced by a junction after planning is reported, and nothing outside the selection is touched. Folders without a file ID (FAT) are checked for links before their content is deleted.
- A hand-off that arrived while Nax-Copy was closing could be acknowledged and then lost. Nax-Copy now refuses hand-offs once it has decided to close and while it asks whether to close with jobs running, so Explorer does that work itself. After the user confirms, it waits up to 30 seconds for the cancelled jobs to stop cleanly.
- Cloud folders (OneDrive placeholders) are entered and deleted like normal folders. Before, they counted as links and failed with "not empty".
- An update asks a running Nax-Copy to close before it replaces its files, so an old Nax-Copy.exe no longer runs next to new files. Explorer is never closed, and Nax-Copy is never killed: with a job running it asks, and if it stays open, its files are replaced at the next restart as before.
- An uninstall now removes the settings, switches, history and logs of the user who uninstalls (`HKCU\Software\NaxCopy` and `%LOCALAPPDATA%\NaxCopy`). An upgrade keeps them.
- The copy hook holds up Explorer's delete for at most about 9 seconds when Nax-Copy doesn't answer (it was up to 23 seconds), and Explorer then deletes the folder itself. The answer has its own, longer budget, so that Explorer rarely deletes a folder that Nax-Copy has already accepted.
- The installed Explorer extension ignores the development switches `AppPath` and `DeleteHookTestProcess` in `HKCU`, which any program of the user could change.
- When UAC is declined, the job file is removed instead of staying in the jobs folder.
- A second Nax-Copy that can't hand its request to the running one now says so in a message box instead of dropping it silently.
- A job that is cancelled just as it starts shows as cancelled, not as failed.
- The delete question shows the full paths when the items come from several folders.
- A small file that a lost drive cut off is no longer kept silently as "skipped". When the drive is back, a file at the target that equals the source counts as copied, the policy "replace" replaces it, and any other file there is left alone and reported, because it may be the incomplete copy or someone else's file.
- Some network servers report the same file ID for every file. Such IDs are ignored, so their files are not taken for "the same file".
- The German message "Nax-Copy konnte nicht erreicht werden" from the Explorer extension showed broken umlauts, because the C++ source was compiled in the ANSI code page.
- The release build always runs the tests that move files between two drives, and it fails when there is no second drive.

## 0.1.13 (2026-10-22)

- A file that another program still has open no longer counts as "needs administrator rights". Moving a PDF that the browser still held after its download showed a UAC prompt, and the job then ran as Administrator. Only a real "access denied" leads to UAC now.
- When the original of a move is in use after its copy has been checked, Nax-Copy keeps trying to delete it for up to 15 seconds. Programs such as a browser finishing a download, a virus scan or Explorer's preview usually let go within that time. Before, it gave up after one second and reported an error, although the copy was complete.
- The error list wraps every message in full instead of cutting it off after one line, and its text can be selected.
- Errors are now worded in the language of the app, with Windows' own error text in the Windows language. Before, they came in English from .NET even in the German version. The same wording appears on the job card and in the history.

## 0.1.12 (2026-10-17)

These fixes come from an external code review. Each was reproduced or confirmed in the code, and each has a smoke test now.

- **Moving a junction to another drive emptied its target.** A selected junction or directory link was followed, so its target's files were copied and then deleted through the link. Such a move is now refused with a visible error. A move within the drive still renames the link, and a copy still copies what the link points to (as Explorer does).
- **Recycling could turn into a permanent delete.** The copy hook remembered folders per Explorer progress window and never forgot them. When a folder was recycled, created again at the same path and something inside it was recycled in the same window, that was taken as Explorer recursing into a permanent delete. Remembered folders now carry their file ID.
- **A handed-over delete could be lost.** A delete that arrived while the window was about to close by itself (within its 400 ms collection window) was dropped, and since Explorer had already skipped the folder, the folder simply stayed. Accepted hand-offs now keep Nax-Copy open until they are queued.
- "Fehlgeschlagene wiederholen" after a delete deletes exactly the items that failed and then their folders if they are empty, instead of whatever is in the selected folders by now. Items that failed with "access denied" go through UAC.
- A move with items from two drives decided between rename and copy from the first item only, so the other drive's items failed with error 17. It is decided per item now, and the queue counts every drive a job touches.
- A folder that can't be read during a delete is reported as itself ("access denied") and not hidden behind its parent's "directory not empty".
- A folder that Explorer leaves behind (too big for the Recycle Bin) and that still has content is an error the card shows, not a note. Nax-Copy waits as long as Explorer keeps deleting in it, instead of 10 s. A Recycle Bin record that can't be removed is an error too.
- Cancelling a job in its last moment could write to freed memory.
- Retrying a copy reads folders again that couldn't be read the first time.
- Replacing an existing file copies to a temporary name first, so a copy that stops half way leaves the original intact.
- Moves between drives keep the creation times of files and folders, as Windows' own move does (checked against it).
- The free-space check counts only what a copy really adds when it replaces existing files.
- The Explorer extension takes over target folders longer than 260 characters too.
- A dialog right after Nax-Copy started (a conflict, for example) could fail because the window wasn't loaded yet.

New:

- **"Mit Nax-Copy löschen"** is in the context menu of files and folders (in the classic menu, which is "Weitere Optionen anzeigen" on Windows 11). It hands the whole selection over, and Nax-Copy asks before it deletes permanently. This is how files can be deleted with Nax-Copy, because Explorer's Delete key never reports files to it.
- **Verlauf** keeps the finished jobs (the newest 1,000) and lists them with their counts, times and first errors.
- **Lost drives:** when a USB disk is unplugged or not ready, the job waits ("Wartet auf Laufwerk F:") and goes on once the disk is back, instead of failing every remaining file.

Speed:

- Checking the copies of many small files costs half as much, because buffers are reused and the source and the copy are read at the same time only for large files (20,000 small files with verification went from 1,910 to 2,100 files/s).
- Measured with a cold cache, reading small files from a USB hard disk is fastest with 8 parallel readers (1,710 to 1,822 files/s, against 579 to 634 with one reader), which is what Nax-Copy already uses. No change was needed.

## 0.1.11 (2026-10-10)

- Two side effects of 0.1.10's speed measurement are fixed. The speed started near 0 and climbed for about 10 seconds (with a remaining time several times too long, such as "noch 3:17" for a 50-second move), and it still dipped when the next large file started. A large file now counts as being copied from its first to its last chunk, because opening and closing it on a USB disk takes a moment with no bytes moving, and the first speed is taken once something has moved. A 5 GB move to a USB hard disk shows 200 MB/s from the first second and 183 to 193 MB/s throughout.

## 0.1.10 (2026-10-10)

- The copy speed no longer dips after each check of a moved file (on a USB disk it dropped from 185 MB/s to 158 MB/s for about 2 seconds). It is now measured only over the time something is being copied, and the check speed only over the time something is being checked. A 5 GB move to a USB hard disk now shows 173 to 186 MB/s throughout.

## 0.1.9 (2026-10-08)

- Moving to another drive checks each copy before it deletes the original, by reading the source and the copy back and comparing them. For a large file on a hard disk this takes about as long as the copy itself, and the card showed nothing of it: the speed sank to "214 B/s" while a 17.5 GB film was read back from a USB disk. The card now says "Prüfe Kopie: 6,2 GB von 17,5 GB" with the speed of the check, and the copy speed is kept for when copying goes on.
- The progress bar and the remaining time include the checks still ahead, so a move to a slow disk no longer sits at "noch 0:37" for minutes.
- The source and the copy are read at the same time when they are on different disks (or both on SSDs), instead of one after the other. On one hard disk they stay one after the other, so that the heads don't seek back and forth.
- Pausing a job also pauses a check in progress.
- The command-line tool showed "0 B/s" during a large file. It now shows the copy speed and the check.

## 0.1.8 (2026-10-05)

- The program file is now `Nax-Copy.exe` (it was `NaxCopy.exe`), matching the product name. The Explorer integration and DiskLoom find it through `HKLM\Software\NaxCopy\AppPath`, which the installer updates, and the old exe and its App Paths entry are removed. Settings and data stay in `%LOCALAPPDATA%\NaxCopy`.
- A process exclusion in a virus scanner has to name the new `Nax-Copy.exe`.

## 0.1.7 (2026-10-03)

- Nax-Copy also takes over deleting from the Recycle Bin, both "Papierkorb leeren" and deleting items there. Each item's content and its Recycle Bin record are removed, and the job card says "aus dem Papierkorb (D:)". For comparison, Explorer emptied 38,468 items (153 GB) at 362 items/s.

## 0.1.6 (2026-10-02)

- Nax-Copy takes over the permanent deletes of folders in Explorer: Shift+Del, and folders too big for the Recycle Bin (after Explorer's own "delete permanently?" question). Deleting to the Recycle Bin stays with Explorer, so it can still be undone. The switch is in the settings: "Endgültiges Löschen von Ordnern im Explorer übernehmen".
- The delete runs on parallel workers, shows its progress like a copy job (items, items/s, time left), can be paused and cancelled, lists what couldn't be deleted (a file in use, for example) and retries it. Junctions and links are removed and never followed, and a drive's root folder is never deleted. Folders that need administrator rights go through UAC.
- Some virus scanners check every file that an unsigned program deletes, one at a time (about 400 files/s for the whole PC). Nax-Copy is faster than Explorer only when it is excluded as a process in the scanner.
- The command-line tool has `nxcopy delete <path>…`.

## 0.1.5 (2026-10-01)

- Updating could take Explorer down. Up to 0.1.4 the installer let Windows offer to close Explorer (which holds the Nax-Copy DLL), and choosing that left Explorer without a taskbar, because an installer running as administrator can't restart the user's Explorer. Now the installer never offers to close anything. The new version is installed before the old one is removed (so the DLL in use is never deleted), and a file in use is replaced at the next restart, without a dialog or a restart prompt. This already applies to the update from 0.1.4.

## 0.1.4 (2026-10-01)

- Nax-Copy replaces Explorer's copy completely again, because targets that need administrator rights (C:\Program Files, for example) and moves whose originals need them are taken over too. Nax-Copy asks through UAC and runs that job in a separate "Nax-Copy (Administrator)" window. Declining shows the job as failed, and "Fehlgeschlagene wiederholen" asks again. The elevated instance runs only the approved job (checked by SHA-256) and accepts nothing else.
- "Neuer Auftrag…" is removed, because Nax-Copy is the Explorer copy engine and not a separate copy program.

## 0.1.3 (2026-09-30)

- Copying into a folder that needs administrator rights (C:\Program Files, for example) failed with "Zugriff verweigert", because Nax-Copy runs without elevation. Such operations, and moves whose originals need elevation to be deleted, now stay with Explorer and its permission prompt.
- "Neuer Auftrag…" refuses such a target with an explanation, and the error list explains "Zugriff verweigert" there.

## 0.1.2 (2026-09-28)

- Closing the window crashed the app (0.1.1), because a layout pass after the window closed touched the closed window. The copies themselves were already done.
- A new job can be started from inside the app: "Neuer Auftrag…" opens a dialog with file and folder pickers (or files can be dragged into it), a destination folder (the last one is offered again) and the choice of copy or move.
- With no jobs, the footer shows only "Einstellungen", and the empty window has the "Neuer Auftrag…" button.

## 0.1.1 (2026-09-28)

- There is one installer instead of two, and the setup shows German on German Windows and English elsewhere.
- The remaining time is right during large files. It was computed from a near-zero file rate and showed hours (2:22:30 for 1.5 minutes left, for example). It now goes by bytes for large files and by the file count for many small ones, and a pause no longer drags the rate down.
- "0 Dateien/s" no longer appears while a large file is copied.
- The window fits its content: there is no empty area under a single job, and it grows for more jobs and for dialogs.
- The settings dialog scrolls, so all settings (including the language) can be reached.
- "Entfernen" is now "Aus Liste entfernen", with a tooltip that says it removes the job from the list while the files stay.

## 0.1.0 (2026-09-28)

- This is the first version. It has a parallel copy engine (CopyFile2, small files many at a time, large files unbuffered with progress), conflict handling with "apply to all", retries, pause, resume and cancel, optional XXH128 verification, same-drive moves as renames and a job queue per disk.
- The WinUI app has job cards, a conflict dialog, an error list, "retry failed" and settings, in German and English.
- Explorer's Ctrl+V and drag and drop are taken over through a drag-and-drop handler DLL, with Explorer's own engine as the fallback when Nax-Copy can't be reached.
- It comes with the `nxcopy` command-line tool and English and German MSI installers.
