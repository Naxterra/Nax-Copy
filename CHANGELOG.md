# Changelog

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
