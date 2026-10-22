# Changelog

## 0.1.13 (2026-10-22)

- A file that another program still has open no longer counts as "needs administrator rights". Moving a PDF that the browser still held after its download showed a UAC prompt, and the job then ran as Administrator. Only a real "access denied" leads to UAC now.
- When the original of a move is in use after its copy has been checked, Nax-Copy keeps trying to delete it for up to 15 seconds. Programs such as a browser finishing a download, a virus scan or Explorer's preview usually let go within that time. Before, it gave up after one second and reported an error, although the copy was complete.
- The error list wraps every message in full instead of cutting it off after one line, and its text can be selected.
- Errors are now worded in the language of the app, with Windows' own error text in the Windows language. Before, they came in English from .NET even in the German version. The same wording appears on the job card and in the history.

## 0.1.12 (2026-10-17)

Fixes from an external code review (all reproduced or confirmed in the code, each with a smoke test now):

- **Moving a junction to another drive emptied its target.** A selected junction or directory link was followed: its
  target's files were copied and then deleted through the link. Such a move is now refused with a visible error; a
  move within the drive still renames the link, and a copy still copies what the link points to (as Explorer does).
- **Recycling could turn into a permanent delete.** The copy hook remembered folders per Explorer progress window and
  never forgot them. A folder recycled and then created again at the same path, with something inside it recycled in
  the same window, was taken as Explorer recursing into a permanent delete. Remembered folders now carry their file ID.
- **A handed-over delete could be lost.** A delete arriving while the window was about to close by itself (within its
  400 ms collection window) was dropped; Explorer had already skipped the folder, so it simply stayed. Accepted
  hand-offs now keep Nax-Copy open until they are queued.
- "Fehlgeschlagene wiederholen" after a delete deletes exactly the items that failed, then their folders if empty,
  instead of whatever is in the selected folders by now. Items that failed with "access denied" go through UAC.
- A move with items from two drives decided rename-or-copy from the first item only (the other drive's items failed
  with error 17). It is decided per item now, and the queue counts every drive a job touches.
- A folder that can't be read during a delete is reported as itself ("access denied"), not hidden behind its parent's
  "directory not empty".
- A folder Explorer leaves behind (too big for the Recycle Bin) that still has content is an error the card shows,
  not a note; Nax-Copy waits as long as Explorer keeps deleting in it, instead of 10 s. A Recycle Bin record that
  can't be removed is an error too.
- Cancelling a job in its last moment could write to freed memory.
- Retrying a copy reads folders again that couldn't be read the first time.
- Replacing an existing file copies to a temporary name first; a copy that stops half way leaves the original intact.
- Moves between drives keep the creation times of files and folders, as Windows' own move does (checked against it).
- The free-space check counts only what a copy really adds when it replaces existing files.
- Explorer extension: target folders longer than 260 characters are taken over too.
- A dialog right after Nax-Copy started (e.g. a conflict) could fail because the window wasn't loaded yet.

New:

- **"Mit Nax-Copy löschen"** in the context menu of files and folders (classic menu; on Windows 11 under
  "Weitere Optionen anzeigen"). Hands the whole selection over; Nax-Copy asks before deleting permanently. This is
  how files can be deleted with Nax-Copy: Explorer's Delete key never reports files to it.
- **Verlauf**: finished jobs are kept (newest 1,000) and listed with counts, time and the first errors.
- **Lost drives**: when a USB disk is unplugged or not ready, the job waits ("Wartet auf Laufwerk F:") and goes on
  once it is back, instead of failing every remaining file.

Speed:

- Checking copies of many small files costs half as much: buffers are reused, and source and copy are read at the
  same time only for large files (20,000 small files with verification: 1,910 → 2,100 files/s).
- Measured with a cold cache: reading small files from a USB hard disk is fastest with 8 parallel readers
  (1,710–1,822 files/s; 1 reader 579–634), which is what Nax-Copy already uses. No change needed.

## 0.1.11 (2026-10-10)

- Fixed two side effects of 0.1.10's speed measurement: the speed started near 0 and climbed for about 10 seconds
  (with a remaining time several times too long, "noch 3:17" for a 50-second move), and it still dipped when the
  next large file started. A large file now counts as being copied from its first to its last chunk (opening and
  closing it on a USB disk takes a moment with no bytes moving), and the first speed is taken once something has moved.
  A 5 GB move to a USB hard disk shows 200 MB/s from the first second and 183-193 MB/s throughout.

## 0.1.10 (2026-10-10)

- The copy speed no longer dips after each check of a moved file (seen on a USB disk: 185 MB/s dropping to 158 MB/s
  for about 2 seconds). It is now measured only over the time something is being copied, and the check speed only
  over the time something is being checked. A 5 GB move to a USB hard disk now shows 173-186 MB/s throughout.

## 0.1.9 (2026-10-08)

- Moving to another drive checks each copy before deleting the original: it reads source and copy back and compares
  them. For a large file on a hard disk this takes about as long as the copy itself, and the card showed nothing of it:
  the speed sank to "214 B/s" while a 17.5 GB film was read back from a USB disk. The card now says
  "Prüfe Kopie: 6,2 GB von 17,5 GB" with the speed of the check; the copy speed is kept for when copying goes on.
- The progress bar and the remaining time include the checks still ahead, so a move to a slow disk no longer sits at
  "noch 0:37" for minutes.
- Source and copy are read at the same time when they are on different disks (or both on SSDs), instead of one after
  the other. On one hard disk they stay one after the other, so the heads don't seek back and forth.
- Pausing a job also pauses a check in progress.
- Command-line tool: the speed shown during a large file was "0 B/s"; it shows the copy speed and the check now.

## 0.1.8 (2026-10-05)

- The program file is now `Nax-Copy.exe` (was `NaxCopy.exe`), matching the product name. The Explorer integration
  and DiskLoom find it through `HKLM\Software\NaxCopy\AppPath`, which the installer updates; the old exe and its
  App Paths entry are removed. Settings and data stay in `%LOCALAPPDATA%\NaxCopy`.
- Bitdefender: the process exclusion has to name `%ProgramFiles%\Nax-Copy\Nax-Copy.exe`.

## 0.1.7 — 2026-10-03

- Nax-Copy also takes over deleting from the Recycle Bin: "Papierkorb leeren" and deleting items there. Each item's
  content and its Recycle Bin record are removed; the job card says "aus dem Papierkorb (D:)". For comparison,
  Explorer emptied 38,468 items (153 GB) at 362 items/s.

## 0.1.6 — 2026-10-02

- Nax-Copy takes over permanent deletes of folders in Explorer: Shift+Del, and folders too big for the Recycle Bin
  (after Explorer's own "delete permanently?" question). Deleting to the Recycle Bin stays with Explorer, so it can
  still be undone. Switch: Settings → "Endgültiges Löschen von Ordnern im Explorer übernehmen".
- The delete runs on parallel workers, shows progress like a copy job (items, items/s, time left), can be paused and
  cancelled, lists what couldn't be deleted (e.g. a file in use) and retries it. Junctions and links are removed,
  never followed; a drive's root folder is never deleted. Folders that need administrator rights go through UAC.
- Note: Bitdefender checks every file an unsigned program deletes, one at a time (~400 files/s for the whole PC).
  Nax-Copy is only faster than Explorer when it is excluded as a process (On-access, ATC/IDS, Ransomware remediation).
- `nxcopy delete <path>…` in the command-line tool.

## 0.1.5 — 2026-10-01

- Fixed: updating could take Explorer down. Up to 0.1.4 the installer let Windows offer to close Explorer (which
  holds the Nax-Copy DLL); choosing that left Explorer without a taskbar, because an installer running as
  administrator can't restart the user's Explorer. Now the installer never offers to close anything: the new version
  is installed before the old one is removed (so the DLL in use is never deleted), and a file in use is replaced at
  the next restart, without a dialog or a restart prompt. This already applies to the update from 0.1.4.

## 0.1.4 — 2026-10-01

- Nax-Copy replaces Explorer's copy completely again: targets that need administrator rights (C:\Program Files …)
  and moves whose originals need them are taken over too. Nax-Copy asks through UAC and runs that job in a separate
  "Nax-Copy (Administrator)" window; declining shows the job as failed, "Fehlgeschlagene wiederholen" asks again.
  The elevated instance runs only the approved job (checked by SHA-256) and accepts nothing else.
- Removed "Neuer Auftrag…": Nax-Copy is the Explorer copy engine, not a separate copy program.

## 0.1.3 — 2026-09-30

- Fixed: copying into a folder that needs administrator rights (e.g. C:\Program Files) failed with "Zugriff
  verweigert", because Nax-Copy runs without elevation. Such operations — and moves whose originals need elevation
  to delete — now stay with Explorer and its permission prompt.
- "Neuer Auftrag…" refuses such a target with an explanation; the error list explains "Zugriff verweigert" there.

## 0.1.2 — 2026-09-28

- Fixed: closing the window crashed the app (0.1.1). A layout pass after the window closed touched the closed
  window; the copies themselves were already done.
- New job from inside the app: "Neuer Auftrag…" opens a dialog with file and folder pickers (or drag files into
  it), a destination folder (the last one is offered again) and copy or move.
- With no jobs, the footer shows only "Einstellungen"; the empty window has the "Neuer Auftrag…" button.

## 0.1.1 — 2026-09-28

- One installer instead of two: the setup shows German on German Windows and English elsewhere.
- Remaining time is right during large files: it was computed from a near-zero file rate and showed hours
  (e.g. 2:22:30 for 1.5 minutes left). It now goes by bytes for large files and by file count for many small ones,
  and a pause no longer drags the rate down.
- "0 Dateien/s" no longer appears while a large file copies.
- The window fits its content: no empty area under a single job; it grows for more jobs and for dialogs.
- The settings dialog scrolls, so all settings (including the language) are reachable.
- "Entfernen" is now "Aus Liste entfernen", with a tooltip: it removes the job from the list, the files stay.

## 0.1.0 — 2026-09-28

- First version: parallel copy engine (CopyFile2, small files many at a time, large files unbuffered with progress),
  conflict handling with "apply to all", retries, pause/resume/cancel, optional XXH128 verification, same-drive moves
  as renames, per-disk job queue.
- WinUI app with job cards, conflict dialog, error list, "retry failed" and settings, in German and English.
- Explorer takeover of Ctrl+V and drag-and-drop through a drag-and-drop handler DLL, with Explorer's own engine as
  fallback when Nax-Copy is unreachable.
- `nxcopy` command-line tool, English and German MSI installers.
