# Changelog

## 0.1.0 — 2026-09-28

- First version: parallel copy engine (CopyFile2, small files many at a time, large files unbuffered with progress),
  conflict handling with "apply to all", retries, pause/resume/cancel, optional XXH128 verification, same-drive moves
  as renames, per-disk job queue.
- WinUI app with job cards, conflict dialog, error list, "retry failed" and settings, in German and English.
- Explorer takeover of Ctrl+V and drag-and-drop through a drag-and-drop handler DLL, with Explorer's own engine as
  fallback when Nax-Copy is unreachable.
- `nxcopy` command-line tool, English and German MSI installers.
