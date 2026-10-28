# Single source for src/NaxCopy/Strings/{en-US,de-DE}/Resources.resw; both languages always get the same keys.
# Run: python tools/strings.py   (then rebuild)
# Keys with a "." are x:Uid properties (XAML); the rest are read in code via LocalizationService.
# Keys ending in "One" are the singular of the key without it (LocalizationService.Plural).
import os
from xml.sax.saxutils import escape

S = {
    # ---- main window (x:Uid)
    "StartNowButton.Content": ("Start now", "Jetzt starten"),
    "CancelJobButton.Content": ("Cancel", "Abbrechen"),
    "ShowErrorsButton.Content": ("Show errors", "Fehler anzeigen"),
    "RetryButton.Content": ("Retry failed", "Fehlgeschlagene wiederholen"),
    "OpenTargetButton.Content": ("Open destination", "Ziel öffnen"),
    "RemoveJobButton.Content": ("Remove from list", "Aus Liste entfernen"),
    "RemoveJobButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip": ("Removes this job from the list. The copied files stay.", "Nimmt den Auftrag aus der Liste. Die kopierten Dateien bleiben erhalten."),
    "EmptyTitle.Text": ("No jobs", "Keine Aufträge"),
    "ClearFinishedButton.Content": ("Clear finished from list", "Erledigte aus Liste entfernen"),
    "ClearFinishedButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip": ("Removes all finished jobs from the list. The copied files stay.", "Nimmt alle erledigten Aufträge aus der Liste. Die kopierten Dateien bleiben erhalten."),
    "SettingsButton.Content": ("Settings", "Einstellungen"),
    "HistoryButton.Content": ("History", "Verlauf"),

    # ---- job cards (code)
    "TitleCopyCount": ("Copy {0} files ({1}) to {2}", "{0} Dateien ({1}) nach {2} kopieren"),
    "TitleCopyCountOne": ("Copy {0} file ({1}) to {2}", "{0} Datei ({1}) nach {2} kopieren"),
    "TitleMoveCount": ("Move {0} files ({1}) to {2}", "{0} Dateien ({1}) nach {2} verschieben"),
    "TitleMoveCountOne": ("Move {0} file ({1}) to {2}", "{0} Datei ({1}) nach {2} verschieben"),
    "TitleCopy": ("Copy {0} items to {1}", "{0} Elemente nach {1} kopieren"),
    "TitleCopyOne": ("Copy {0} item to {1}", "{0} Element nach {1} kopieren"),
    "TitleMove": ("Move {0} items to {1}", "{0} Elemente nach {1} verschieben"),
    "TitleMoveOne": ("Move {0} item to {1}", "{0} Element nach {1} verschieben"),
    "TitleDeleteCount": ("Delete {0} items ({1}) from {2}", "{0} Elemente ({1}) aus {2} löschen"),
    "TitleDeleteCountOne": ("Delete {0} item ({1}) from {2}", "{0} Element ({1}) aus {2} löschen"),
    "TitleDelete": ("Delete {0} items from {1}", "{0} Elemente aus {1} löschen"),
    "TitleDeleteOne": ("Delete {0} item from {1}", "{0} Element aus {1} löschen"),
    "FromRecycleBin": ("the Recycle Bin ({0})", "dem Papierkorb ({0})"),
    "RetryPrefix": ("Retry: ", "Wiederholung: "),
    "Pause": ("Pause", "Pausieren"),
    "Resume": ("Resume", "Fortsetzen"),
    "StateWaiting": ("Waiting", "Wartet"),
    "StatePlanning": ("Preparing…", "Wird vorbereitet…"),
    "StateRunning": ("Running", "Läuft"),
    "StatePaused": ("Paused", "Pausiert"),
    "StateDone": ("Done", "Fertig"),
    "StateDoneWithErrors": ("Done, {0} errors", "Fertig, {0} Fehler"),
    "StateDoneWithErrorsOne": ("Done, {0} error", "Fertig, {0} Fehler"),
    "StateCancelled": ("Cancelled", "Abgebrochen"),
    "StateFailed": ("Failed", "Fehlgeschlagen"),
    "WaitingDetail": ("Waits for the job that uses the same drive. “Start now” runs both at once.",
                      "Wartet auf den Auftrag, der dasselbe Laufwerk nutzt. „Jetzt starten“ lässt beide gleichzeitig laufen."),
    "ProgressBytes": ("{0} of {1}", "{0} von {1}"),
    "ProgressFiles": ("{0} of {1} files", "{0} von {1} Dateien"),
    "ProgressFilesOne": ("{0} of {1} file", "{0} von {1} Datei"),
    "ProgressItems": ("{0} of {1} items", "{0} von {1} Elementen"),
    "ProgressItemsOne": ("{0} of {1} item", "{0} von {1} Element"),
    "ProgressItemSpeed": ("{0} items/s", "{0} Elemente/s"),
    "ProgressSpeed": ("{0}/s, {1} files/s", "{0}/s, {1} Dateien/s"),
    "ProgressSpeedBytes": ("{0}/s", "{0}/s"),
    "ProgressRemaining": ("{0} left", "noch {0}"),
    "ProgressVerifying": ("checking the copy: {0} of {1}", "Prüfe Kopie: {0} von {1}"),
    "DeleteConfirmTitle": ("Delete {0} items permanently?", "{0} Elemente endgültig löschen?"),
    "DeleteConfirmTitleOne": ("Delete {0} item permanently?", "{0} Element endgültig löschen?"),
    "DeleteConfirmBody": ("They are not moved to the Recycle Bin and can't be restored.", "Sie werden nicht in den Papierkorb verschoben und lassen sich nicht wiederherstellen."),
    "DeleteConfirmMore": ("and {0} more", "und {0} weitere"),
    "DeleteConfirmButton": ("Delete permanently", "Endgültig löschen"),
    "DeleteConfirmAdmin": ("This needs administrator rights, so Windows asks next.", "Dafür sind Administratorrechte nötig, deshalb fragt Windows gleich nach."),
    "HandoffFailed": ("Nax-Copy is already running but didn't answer, so this request was not carried out.", "Nax-Copy läuft bereits, hat aber nicht geantwortet. Der Auftrag wurde deshalb nicht ausgeführt."),
    "FailSameFile": ("Source and target are the same file under two paths, so nothing was changed.", "Quelle und Ziel sind dieselbe Datei unter zwei Pfaden, deshalb wurde nichts geändert."),
    "FailFolderChanged": ("This folder was replaced after planning (for example by a link), so its content was not deleted.", "Dieser Ordner wurde nach der Planung ersetzt (zum Beispiel durch eine Verknüpfung), deshalb wurde sein Inhalt nicht gelöscht."),
    "DialogCancel": ("Cancel", "Abbrechen"),
    "DialogClose": ("Close", "Schließen"),
    "FailSourceNotDeleted": ("Copied and checked, but the original could not be deleted: {0}", "Kopiert und geprüft, aber das Original konnte nicht gelöscht werden: {0}"),
    "FailVerifyMismatch": ("The check failed because the copy differs from the original. The original was kept.", "Die Prüfung ist fehlgeschlagen, weil die Kopie vom Original abweicht. Das Original wurde behalten."),
    "FailVerifyError": ("The copy could not be checked, so the original was kept: {0}", "Die Kopie konnte nicht geprüft werden, deshalb wurde das Original behalten: {0}"),
    "FailLinkNotMoved": ("This is a link to {0}. Links are only moved within one drive, so nothing was copied or deleted.", "Das ist eine Verknüpfung auf {0}. Verknüpfungen werden nur innerhalb eines Laufwerks verschoben, deshalb wurde nichts kopiert oder gelöscht."),
    "FailIntoItself": ("A folder cannot be copied or moved into itself.", "Ein Ordner kann nicht in sich selbst kopiert oder verschoben werden."),
    "FailSourceGone": ("The original no longer exists.", "Das Original ist nicht mehr vorhanden."),
    "FailFolderReplacesFile": ("A folder cannot replace an existing file.", "Ein Ordner kann keine vorhandene Datei ersetzen."),
    "FailFolderLeft": ("The folder was left in place because it still contains {0} items that Explorer didn't delete.", "Der Ordner wurde nicht entfernt, weil er noch {0} Elemente enthält, die der Explorer nicht gelöscht hat."),
    "FailBinRecord": ("The Recycle Bin entry could not be removed: {0}", "Der Papierkorb-Eintrag konnte nicht entfernt werden: {0}"),
    "FailDriveRoot": ("A drive's root folder is never deleted.", "Der Stammordner eines Laufwerks wird nie gelöscht."),
    "FailNoSpace": ("There is not enough free space: {0} are needed, but only {1} are free.", "Es ist nicht genug Platz frei: {0} werden gebraucht, aber nur {1} sind frei."),
    "HistoryTitle": ("History", "Verlauf"),
    "HistoryEmpty": ("No finished jobs yet.", "Noch keine erledigten Aufträge."),
    "HistoryClear": ("Clear history", "Verlauf leeren"),
    "HistoryMoreFailures": ("and {0} more errors", "und {0} weitere Fehler"),
    "StateWaitingForDrive": ("Waiting for drive", "Wartet auf Laufwerk"),
    "WaitingForDriveDetail": ("{0} can't be reached. The job goes on as soon as the drive is back; Cancel ends it.", "{0} ist nicht erreichbar. Der Auftrag geht weiter, sobald das Laufwerk wieder da ist; „Abbrechen“ beendet ihn."),
    "ProgressVerifyingPercent": ("checking a copy: {0}", "prüfe Kopie: {0}"),
    "ProgressErrors": ("{0} errors", "{0} Fehler"),
    "ProgressErrorsOne": ("{0} error", "{0} Fehler"),
    "DoneCopied": ("{0} copied", "{0} kopiert"),
    "DoneMoved": ("{0} moved", "{0} verschoben"),
    "DoneSkipped": ("{0} skipped", "{0} übersprungen"),
    "DoneVerified": ("{0} verified", "{0} geprüft"),
    "DoneTime": ("{0} in {1} ({2}/s)", "{0} in {1} ({2}/s)"),
    "DoneDeleted": ("{0} deleted", "{0} gelöscht"),
    "DoneDeleteTime": ("{0} freed in {1} ({2} items/s)", "{0} freigegeben in {1} ({2} Elemente/s)"),

    # ---- window (code)
    "EmptyIntegrationOn": ("Copy, cut, paste, drag and permanently delete (Shift+Del) in Explorer as usual. Nax-Copy takes over, and the job shows up here. Moves within one drive and deleting to the Recycle Bin stay with Explorer, because they are instant.",
                           "Kopieren, Ausschneiden, Einfügen, Ziehen und endgültig Löschen (Umschalt+Entf) im Explorer wie gewohnt. Nax-Copy übernimmt, und der Auftrag erscheint hier. Verschieben innerhalb eines Laufwerks und Löschen in den Papierkorb bleiben beim Explorer, weil sie sofort gehen."),
    "EmptyIntegrationOff": ("The Explorer takeover is switched off in Settings, so Explorer copies as usual.",
                            "Die Übernahme im Explorer ist in den Einstellungen ausgeschaltet; der Explorer kopiert wie gewohnt."),
    "EmptyNoIntegration": ("The Explorer integration is not installed. Reinstall Nax-Copy to have it take over copy and paste.",
                           "Die Explorer-Integration ist nicht installiert. Installieren Sie Nax-Copy neu, damit es Kopieren und Einfügen übernimmt."),
    "SummaryRunning": ("{0} running", "{0} laufen"),
    "SummaryRunningOne": ("{0} running", "{0} läuft"),
    "SummaryWaiting": ("{0} waiting", "{0} warten"),
    "SummaryWaitingOne": ("{0} waiting", "{0} wartet"),
    "SummaryFinished": ("{0} finished", "{0} erledigt"),
    "CloseRunningTitle": ("Jobs are still running", "Es laufen noch Aufträge"),
    "CloseRunningBody": ("Closing cancels them. Files already copied stay where they are; a file in progress is removed. What was already deleted stays deleted.",
                         "Beim Schließen werden sie abgebrochen. Bereits kopierte Dateien bleiben erhalten, eine halb kopierte Datei wird entfernt. Bereits Gelöschtes bleibt gelöscht."),
    "CloseRunningConfirm": ("Cancel jobs and close", "Aufträge abbrechen und schließen"),
    "CloseRunningKeep": ("Keep running", "Weiterlaufen lassen"),
    "ErrorsTitle": ("{0} errors", "{0} Fehler"),
    "ErrorsTitleOne": ("{0} error", "{0} Fehler"),
    "ElevationDeclined": ("Needs administrator rights, which were not granted. Retry“Retry failed” asks again.",
                          "Braucht Administratorrechte, die nicht erteilt wurden. Fehlgeschlagene„Fehlgeschlagene wiederholen“ fragt erneut."),
    "ElevationFailed": ("Needs administrator rights, but the elevated Nax-Copy could not be started: {0}",
                        "Braucht Administratorrechte, aber Nax-Copy konnte nicht mit Administratorrechten gestartet werden: {0}"),
    "TitleElevated": ("Nax-Copy (Administrator)", "Nax-Copy (Administrator)"),
    "ErrorsCopy": ("Copy list", "Liste kopieren"),
    "Close": ("Close", "Schließen"),

    # ---- conflict dialog (code)
    "ConflictTitle": ("File already exists", "Datei existiert bereits"),
    "ConflictBody": ("The destination already has a file named “{0}”.", "Im Ziel gibt es bereits eine Datei „{0}“."),
    "ConflictSource": ("New", "Neu"),
    "ConflictTarget": ("Existing", "Vorhanden"),
    "ConflictNewer": ("(newer)", "(neuer)"),
    "ConflictApplyToAll": ("Do this for all conflicts in this job", "Für alle Konflikte in diesem Auftrag"),
    "ConflictReplace": ("Replace", "Ersetzen"),
    "ConflictKeepBoth": ("Keep both", "Beide behalten"),
    "ConflictSkip": ("Skip", "Überspringen"),

    # ---- settings (x:Uid + code)
    "SettingsDialog.Title": ("Settings", "Einstellungen"),
    "SettingsDialog.PrimaryButtonText": ("Save", "Speichern"),
    "SettingsDialog.CloseButtonText": ("Cancel", "Abbrechen"),
    "SettingsIntegration.Header": ("Take over copy, paste and drag in Explorer", "Kopieren, Einfügen und Ziehen im Explorer übernehmen"),
    "SettingsIntegrationHint": ("When off, Explorer copies with its own engine again. Takes effect immediately.",
                                "Ausgeschaltet kopiert der Explorer wieder selbst. Gilt sofort."),
    "SettingsIntegrationMissing": ("The Explorer integration is not installed.", "Die Explorer-Integration ist nicht installiert."),
    "SettingsDelete.Header": ("Take over permanent deleting of folders in Explorer", "Endgültiges Löschen von Ordnern im Explorer übernehmen"),
    "SettingsDeleteHint.Text": ("Shift+Del, folders too big for the Recycle Bin, and emptying the Recycle Bin. Deleting to the Recycle Bin stays with Explorer. Takes effect immediately.",
                                "Umschalt+Entf, Ordner, die zu groß für den Papierkorb sind, und Leeren des Papierkorbs. Löschen in den Papierkorb bleibt beim Explorer. Gilt sofort."),
    "SettingsConflict.Header": ("When a file already exists", "Wenn eine Datei bereits existiert"),
    "PolicyAsk": ("Ask", "Fragen"),
    "PolicyOverwrite": ("Replace", "Ersetzen"),
    "PolicyOverwriteIfNewer": ("Replace if newer", "Ersetzen, wenn neuer"),
    "PolicySkip": ("Skip", "Überspringen"),
    "PolicyKeepBoth": ("Keep both (numbered copy)", "Beide behalten (nummerierte Kopie)"),
    "SettingsVerify.Header": ("Verify copies (reads everything twice)", "Kopien prüfen (liest alles zweimal)"),
    "SettingsVerifyHint.Text": ("Compares a checksum of each file with its copy, read back from the disk. Moves to another drive are always verified before the original is deleted.",
                                "Vergleicht eine Prüfsumme jeder Datei mit ihrer Kopie, direkt vom Datenträger gelesen. Verschieben auf ein anderes Laufwerk wird immer geprüft, bevor das Original gelöscht wird."),
    "SettingsQueue.Header": ("Jobs on the same drive run one after another", "Aufträge auf demselben Laufwerk nacheinander ausführen"),
    "SettingsClose.Header": ("Close the window when all jobs finished without errors", "Fenster schließen, wenn alle Aufträge fehlerfrei fertig sind"),
    "SettingsLanguage.Header": ("Language", "Sprache"),
    "SettingsLanguageHint.Text": ("Takes effect the next time Nax-Copy starts.", "Wird beim nächsten Start von Nax-Copy übernommen."),
}

HEADER = '''<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
'''

root = os.path.join(os.path.dirname(__file__), "..", "src", "NaxCopy", "Strings")
for index, culture in enumerate(["en-US", "de-DE"]):
    folder = os.path.join(root, culture)
    os.makedirs(folder, exist_ok=True)
    lines = [HEADER]
    for key in sorted(S):
        lines.append(f'  <data name="{escape(key)}" xml:space="preserve"><value>{escape(S[key][index])}</value></data>\n')
    lines.append("</root>\n")
    with open(os.path.join(folder, "Resources.resw"), "w", encoding="utf-8") as f:
        f.writelines(lines)
print(f"{len(S)} keys written for en-US and de-DE")
