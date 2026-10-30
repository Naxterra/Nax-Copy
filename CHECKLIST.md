# Must-never-happen checklist

This list names what Nax-Copy must never do. Every release report marks each item either with the test that verifies it (`file::test`) or as NOT VERIFIED. The tests live in `tests/NaxCopy.Core.SmokeTests/Program.cs`, and each one is named by the text of its check.

## Data

1. Nax-Copy must never delete the original of a move before its copy has been verified, and never after the verification failed.
2. Nax-Copy must never lose the original of a file when a copy or move stops halfway, whether through Cancel, a crash or a drive that disappears.
3. Nax-Copy must never destroy an existing file that it was told to replace before the new copy is complete.
4. Nax-Copy must never overwrite an existing file without the user's choice (the conflict question or a conflict policy the user set).
5. Nax-Copy must never follow a junction or symbolic link in a way that copies, moves or deletes content outside the user's selection.
6. Nax-Copy must never delete anything the user did not select. This includes a retry, which deletes only what failed, and the Recycle Bin, where only the selected items and their own records are removed.
7. Nax-Copy must never delete the root folder of a drive.
8. Nax-Copy must never turn a delete into the Recycle Bin into a permanent delete.
9. Nax-Copy must never copy or move a folder into itself.

## Honesty about results

10. Nax-Copy must never report a job as finished without errors when something was not copied, moved or deleted.
11. Nax-Copy must never lose a copy, move or delete that Explorer handed over and then skipped itself.

## Rights and security

12. Nax-Copy must never ask for administrator rights when they are not needed.
13. Nax-Copy must never run anything with administrator rights that the user did not approve in the UAC prompt, and no other program must be able to make the elevated instance do something else.

## System

14. Nax-Copy must never crash or hang explorer.exe.
15. The installer must never close or restart Explorer, and an upgrade must never leave Explorer without its shell.
16. An uninstall must never leave registry entries, the Explorer extension, the copy hook, the context-menu verb, scheduled sync tasks or program files behind. The settings, history and logs of the user who uninstalls are removed too; other users' profiles keep theirs, because a per-machine installer can't reach them.
